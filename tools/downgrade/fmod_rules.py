"""Rubinite's sound without FMOD. The game plays everything through FMOD Studio 2.3.8, whose native library has
no PS Vita build. FMOD for Unity's managed code stays; its P/Invokes into fmodstudio go to RubCompat
(StubAssembly --redirect, compat/FmodNative.cs), which plays the events on Unity's audio (compat/FmodRuntime.cs)
from what this rule writes into the project:

  - Assets/Resources/FmodData/events.json: events (timelines, parameter sheets, nested events, transitions,
    automation, modulators, 3D distances, output bus), snapshots, mixer buses, VCAs, parameters, banks, clips,
    read from the banks by fmod_bank.py, with indexes instead of GUIDs for JsonUtility.
  - Assets/Resources/FmodData/<bank>/<n>_<name>.wav: every waveform an event plays, decoded from the banks' FSB5
    by vgmstream into work/fmod-clips/<bank>/, and processed for the platform into work/fmod-clips/<platform>/.

On the PS Vita (RUB_FMOD_RATE, default 24000 there, 48000 elsewhere) the clips kept in memory are halved to 24 kHz
(a half-band low-pass, then every second sample): 1340 of them, 9228 channel-seconds, would take 211 MB as 48 kHz
HEVAG, 106 MB at 24 kHz, and the runtime loads only the clips of the events the game creates. A clip of
RUB_FMOD_STREAM_MIN seconds or more (default 30) streams, whatever FMOD did: FMOD streamed 98 waveforms of 3.5 to
255 s, but kept others of up to 134 s in memory (Master_LevelBGM_Memory's phase 1, stereo), which would be 6 MB
each on the PS Vita. An AudioSource opens a streamed clip on the main thread (35 ms on the PS Vita, butcher-vita
measured), so the short ones FMOD streamed stay in memory.

Instruments at -60 dB or lower (with their tracks) and no volume automation are left out (TitleMenu has a muted 98 s copy of its
theme that would otherwise load). docs/audio.md says what the runtime covers and approximates. Run as a script,
it prints the data's summary; --json writes the data file."""

import json
import os
import re
import shutil
import subprocess
import struct
import sys
from collections import Counter
from pathlib import Path

import numpy as np

import fmod_bank as fb
from common import EXTERNAL, WORK, folder_meta, game_data, guid_for, log, meta_of, stable_meta

DATA = Path('Assets') / 'Resources' / 'FmodData'
VGMSTREAM = EXTERNAL / 'vgmstream' / 'vgmstream-cli.exe'
CLIP_CACHE = WORK / 'fmod-clips'
SILENT_DB = -60.0
# The Steam release's counts (build 26734516): a game update the reader misreads stops the build.
EXPECTED = {'events': 966, 'snapshots': 11, 'parameters': 37, 'clips': 1300, 'vcas': 3}
# Instrument kinds and property indexes, as compat/FmodRuntime.cs reads them.
KIND = {'single': 0, 'multi': 1, 'scatterer': 2, 'event': 3, 'snapshot': 4, 'command': 5}
PROP_USED = (fb.PROP_VOLUME, fb.PROP_PITCH, fb.PROP_INTENSITY, fb.PROP_FADE)
# FMOD's DSP_PAN and DSP_OBJECTPAN parameter indexes: 3D rolloff, minimum and maximum distance, and whether the
# effect's range overrides the event's.
PAN_PARAMS = {fb.DSP_PAN: (11, 12, 13, 23), fb.DSP_OBJECTPAN: (1, 2, 3, 10)}


def platform_settings(platform):
    rate = int(os.environ.get('RUB_FMOD_RATE') or (24000 if platform == 'vita' else 48000))
    stream_min = float(os.environ.get('RUB_FMOD_STREAM_MIN') or 30)
    if rate not in (24000, 48000):
        sys.exit(f'RUB_FMOD_RATE={rate}: 24000 or 48000')
    return rate, stream_min


def fmod_guid(raw: bytes):
    """FMOD.GUID's four ints (Data1..Data4) from a bank GUID (.NET byte order, as FMOD.GUID(Guid) reads it)."""
    return list(struct.unpack('<4i', raw))


def clip_path(bank: str, subsound: fb.Subsound):
    safe = re.sub(r'[^A-Za-z0-9_.-]+', '_', subsound.name).strip('_.')[:48] or 'clip'
    return f'{re.sub(r"[^A-Za-z0-9]+", "", bank)}/{subsound.index:04d}_{safe}'


class Builder:
    """The project as the runtime's data: arrays of plain objects, indexes instead of GUIDs."""

    def __init__(self, project: fb.Project, rate: int, stream_min: float):
        self.p = project
        self.rate, self.stream_min = rate, stream_min
        self.clips, self.clip_index = [], {}
        self.instruments, self.instrument_index = [], {}
        self.buses, self.bus_index = [], {}
        self.params, self.param_index = [], {}
        self.events, self.event_index = [], {}
        self.snapshots, self.snapshot_index = [], {}
        self.banks = [b.name for b in project.banks]
        self.notes = Counter()

    def path(self, guid):
        return self.p.path(guid)

    # ------------------------------------------------------------ leaves

    def clip(self, waveform_guid):
        w = self.p.waveforms[waveform_guid]
        key = (w.bank, w.subsound)
        if key not in self.clip_index:
            s = self.p.subsound(w)
            seconds = s.samples / s.rate
            stream = seconds >= self.stream_min
            rate = s.rate if stream or self.rate >= s.rate else self.rate
            self.clip_index[key] = len(self.clips)
            self.clips.append({
                'path': clip_path(w.bank, s), 'bank': w.bank, 'subsound': s.index, 'name': s.name,
                # Halving keeps every second sample, the first included: ceil(n / 2) of them.
                'samples': -(-s.samples * rate // s.rate), 'sourceSamples': s.samples, 'rate': rate,
                'channels': s.channels, 'stream': stream, 'fmodStream': w.stream,
            })  # fmt: skip
        return self.clip_index[key]

    def parameter(self, guid):
        if guid not in self.param_index:
            prm = self.p.parameters[guid]
            self.param_index[guid] = len(self.params)
            self.params.append({
                'name': prm.name, 'guid': fmod_guid(guid), 'minimum': prm.minimum, 'maximum': prm.maximum,
                'defaultValue': prm.default, 'global': prm.is_global, 'discrete': bool(prm.flags & fb.PARAM_DISCRETE),
                'labeled': bool(prm.flags & fb.PARAM_LABELED), 'distance': prm.kind == 1, 'labels': prm.labels,
            })  # fmt: skip
        return self.param_index[guid]

    def mixer_bus(self, guid):
        """A mixer bus (group, return or the master) by GUID: its index, parents first."""
        if guid in self.bus_index:
            return self.bus_index[guid]
        bus = self.p.buses[guid]
        parent = self.mixer_bus(bus.parent) if bus.parent != fb.ZERO and bus.parent in self.p.buses else -1
        for effect_guid in bus.effects:
            effect = self.p.effects.get(effect_guid)
            if effect and effect.kind == 'dsp' and effect.dsp not in (fb.DSP_PAN, fb.DSP_OBJECTPAN, 7):
                self.notes[f'mixer effect left out: {fb.DSP_NAMES.get(effect.dsp, effect.dsp)}'] += 1
            elif effect and effect.kind == 'send':
                self.notes['mixer send left out (reverb returns)'] += 1
        self.bus_index[guid] = len(self.buses)
        path = self.path(guid)
        self.buses.append({'path': path, 'guid': fmod_guid(guid), 'parent': parent, 'volume': bus.volume})
        return self.bus_index[guid]

    # ------------------------------------------------------------ properties

    def prop(self, owner, index):
        return self.p.props.get(owner, {}).get(index)

    def value_map(self, owner, index):
        prop = self.prop(owner, index)
        return self.p.maps.get(prop.map) if prop else None

    def modulators(self, owner, index):
        prop = self.prop(owner, index)
        return [self.p.modulators[g] for g in (prop.modulators if prop else []) if g in self.p.modulators]

    def randomness(self, owner, index):
        return sum(m.values.get('amount', 0.0) for m in self.modulators(owner, index) if m.kind == fb.MOD_RANDOM)

    def envelope(self, owner):
        """(attack, release) seconds of an AHDSR on an object's volume, (0, 0) for none."""
        for m in self.modulators(owner, fb.PROP_VOLUME):
            if m.kind == fb.MOD_AHDSR and m.values:
                return m.values['attack'] / 1000.0, m.values['release'] / 1000.0
        return 0.0, 0.0

    def has_volume_automation(self, owner):
        prop = self.prop(owner, fb.PROP_VOLUME)
        return bool(prop and prop.controllers)

    def note_unread_modulators(self, owner):
        for prop in self.p.props.get(owner, {}).values():
            for g in prop.modulators:
                m = self.p.modulators.get(g)
                if m and m.kind not in (fb.MOD_AHDSR, fb.MOD_RANDOM):
                    self.notes[f'modulator kind {m.kind} left out'] += 1

    # ------------------------------------------------------------ instruments

    def instrument(self, guid):
        if guid in self.instrument_index:
            return self.instrument_index[guid]
        inst = self.p.instruments[guid]
        kind = inst.kind
        target = self.p.events.get(inst.event) if kind == 'event' else None
        if target is not None and target.snapshot != fb.ZERO:
            kind = 'snapshot'
        attack, release = self.envelope(guid)
        self.note_unread_modulators(guid)
        entry = {
            'kind': KIND[kind], 'clip': -1, 'children': [], 'weights': [], 'shuffle': inst.playlist_mode != 1,
            'loopCount': inst.loop_count, 'volume': inst.volume, 'pitch': inst.pitch,
            'volumeRandom': self.randomness(guid, fb.PROP_VOLUME), 'pitchRandom': self.randomness(guid, fb.PROP_PITCH),
            'startOffset': inst.start_offset, 'startOffsetRandom': self.randomness(guid, fb.PROP_START_OFFSET),
            'trim': inst.trim, 'attack': attack, 'release': release, 'probability': inst.probability,
            'delayMin': inst.delay[0] / 1000.0, 'delayMax': inst.delay[1] / 1000.0,
            'maxVoices': inst.max_voices if 0 < inst.max_voices < 0x7FFFFFFF else 0,
            'event': -1, 'snapshot': -1, 'intensity': inst.intensity,
            'intervalMin': 0.0, 'intervalMax': 0.0, 'spawnRate': 100.0, 'spawnCount': 0,
        }  # fmt: skip
        index = len(self.instruments)
        self.instrument_index[guid] = index
        self.instruments.append(entry)
        if kind == 'single':
            entry['clip'] = self.clip(inst.waveform)
        elif kind in ('multi', 'scatterer'):
            entry['children'] = [self.instrument(child) for child, _ in inst.playlist]
            entry['weights'] = [weight for _, weight in inst.playlist]
            if kind == 'scatterer':
                entry['intervalMin'] = inst.scatter['interval_min']
                entry['intervalMax'] = inst.scatter['interval_max']
                entry['spawnRate'] = inst.scatter['spawn_rate']
                entry['spawnCount'] = inst.scatter['count']
        elif kind == 'event':
            entry['event'] = self.event(inst.event)
        elif kind == 'snapshot':
            entry['snapshot'] = self.snapshot(target)
        elif kind == 'command':
            self.notes['command instrument left out'] += 1
        return index

    def silent(self, guid):
        inst = self.p.instruments[guid]
        return inst.kind in ('single', 'multi') and inst.volume <= SILENT_DB and not self.has_volume_automation(guid)

    # ------------------------------------------------------------ events

    def chain(self, guid, stop):
        """The event's buses from an instrument's track up to (not including) its master bus."""
        found = []
        while guid not in (stop, fb.ZERO) and len(found) < 16:
            bus = self.p.buses.get(guid)
            if bus is None or bus.kind != 'GBSB':
                break
            found.append(guid)
            guid = bus.parent
        return found

    def conditions(self, condition: fb.Condition, slots):
        """(parameter slots, minimums, maximums, stopping) of a condition program."""
        params, lows, highs, stopping = [], [], [], False
        for op in condition.ops:
            if op[0] == 'parameter':
                if op[1] not in slots:
                    self.notes['condition on a parameter the event lacks'] += 1
                    continue
                params.append(slots[op[1]])
                lows.append(op[3])
                highs.append(op[4])
            elif op[0] == 'unknown' and op[1] & 0xFF == fb.OP_UNKNOWN_3:
                stopping = True
        return params, lows, highs, stopping

    def event(self, guid):
        """An event's index; nested events (no path) and snapshots too."""
        if guid in self.event_index:
            return self.event_index[guid]
        e = self.p.events[guid]
        index = len(self.events)
        self.event_index[guid] = index
        entry = {'path': self.path(guid), 'guid': fmod_guid(guid)}
        self.events.append(entry)
        entry.update(self.event_body(e))
        return index

    def event_body(self, e: fb.Event):
        p = self.p
        timeline = p.timelines.get(e.timeline)
        master, input_bus = p.buses.get(e.master_bus), p.buses.get(e.input_bus)
        layouts = [p.layouts[g] for g in e.layouts if g in p.layouts]
        slots = {}
        for layout in layouts:
            if layout.parameter in p.parameters:
                slots.setdefault(layout.parameter, len(slots))
        param_guids = list(slots)
        params = [self.parameter(g) for g in param_guids]
        # 3D: the panner on the event's master bus.
        pan = next((p.effects[g] for g in (master.effects if master else []) if g in p.effects and
                    p.effects[g].dsp in PAN_PARAMS), None)  # fmt: skip
        rolloff, min_distance, max_distance = 0, e.min_distance, e.max_distance
        if pan is not None and len(pan.params) > max(PAN_PARAMS[pan.dsp]):
            r, lo, hi, override = PAN_PARAMS[pan.dsp]
            rolloff = int(pan.params[r] or 0)
            if pan.params[override]:
                min_distance, max_distance = pan.params[lo], pan.params[hi]
        for bus_guid in [e.master_bus, *e.tracks]:
            bus = p.buses.get(bus_guid)
            for effect_guid in bus.effects if bus else []:
                effect = p.effects.get(effect_guid)
                if effect and effect.kind == 'dsp' and effect.dsp not in (*PAN_PARAMS, 7):
                    self.notes[f'event effect left out: {fb.DSP_NAMES.get(effect.dsp, effect.dsp)}'] += 1
            self.note_unread_modulators(bus_guid)
        attack, release = self.envelope(e.master_bus)
        placements, controllers_for = [], {}
        sources = []  # (instrument GUID, start, length, async, sheet)
        for pl in timeline.placements if timeline else []:
            sources.append((pl.instrument, pl.start, pl.length, pl.asynchronous, False))
        for layout in layouts:
            for g in layout.instruments:
                sources.append((g, 0, 0, True, True))
        for inst_guid, start, length, asynchronous, sheet in sources:
            inst = p.instruments.get(inst_guid)
            if inst is None:
                continue
            if inst.kind == 'command':
                self.notes['command instrument left out'] += 1
                continue
            if self.silent(inst_guid):
                self.notes['silent instrument left out'] += 1
                continue
            tracks = self.chain(inst.bus, e.master_bus)
            # A track muted in the mixer of the event (-80 dB, no automation): FocusItem's and RubyMovement's spare
            # layers.
            track_db = sum(p.buses[t].volume for t in tracks)
            if inst.kind in ('single', 'multi') and track_db + inst.volume <= SILENT_DB and not any(
                self.has_volume_automation(g) for g in [inst_guid, *tracks]
            ):
                self.notes['instrument on a muted track left out'] += 1
                continue
            cparams, lows, highs, _ = self.conditions(inst.trigger, slots)
            placements.append({
                'instrument': self.instrument(inst_guid), 'start': start, 'length': length,
                'async': asynchronous or sheet, 'sheet': sheet,
                'volume': track_db, 'automation': [],
                'parameters': cparams, 'minimum': lows, 'maximum': highs,
            })  # fmt: skip
            controllers_for[len(placements) - 1] = {inst_guid, *tracks, e.master_bus, e.input_bus}
        markers, marker_at = [], {}
        for m in timeline.markers if timeline else []:
            marker_at[m.guid] = m.position
            if m.name:
                markers.append({'name': m.name, 'position': m.position})
        transitions = []
        for t in timeline.transitions if timeline else []:
            if t.destination not in marker_at:
                self.notes['transition to no marker left out'] += 1
                continue
            cparams, lows, highs, stopping = self.conditions(t.condition, slots)
            unit, count = t.quantization
            transitions.append({
                'start': t.start, 'end': t.end, 'destination': marker_at[t.destination],
                'parameters': cparams, 'minimum': lows, 'maximum': highs, 'stopping': stopping,
                'quantization': unit, 'quantizationCount': count, 'chance': t.chance,
                'fadeOut': t.timeline.fade_out if t.timeline else 0, 'fadeIn': t.timeline.fade_in if t.timeline else 0,
            })  # fmt: skip
            if t.timeline and t.timeline.placements:
                self.notes['transition timeline instruments left out'] += 1
        automation = []
        sources = [(c, -1) for c in (timeline.controllers if timeline else [])]
        sources += [(c, slots[layout.parameter]) for layout in layouts if layout.parameter in slots
                    for c in layout.controllers]  # fmt: skip
        for controller_guid, slot in sources:
            controller = p.controllers.get(controller_guid)
            curve = p.curves.get(controller.curve) if controller else None
            if controller is None or curve is None:
                continue
            if controller.prop not in PROP_USED:
                self.notes[f'automation of property {controller.prop} left out'] += 1
                continue
            points = fb.curve_points(curve, slot < 0)
            value_map = self.value_map(controller.target, controller.prop)
            xs, ys, steps = mapped_curve(points, value_map)
            if len(xs) > len(points):
                self.notes['automation segments split at their property map\'s corners'] += 1
            if controller.prop == fb.PROP_INTENSITY:
                ys = [y / 100.0 if value_map and max(abs(v) for v in ys) > 1.5 else y for y in ys]
            a = len(automation)
            automation.append({'property': controller.prop, 'parameter': slot, 'x': xs, 'y': ys, 'step': steps})
            hit = False
            for i, targets in controllers_for.items():
                if controller.target in targets:
                    placements[i]['automation'].append(a)
                    hit = True
            if not hit:
                self.notes['automation of an object no instrument plays through'] += 1
        tempos = [{'position': t.position, 'bpm': t.bpm, 'upper': t.upper, 'lower': t.lower}
                  for t in (timeline.tempos if timeline else [])]  # fmt: skip
        length = max([pl['start'] + pl['length'] for pl in placements] + [m.position + m.length for m in
                     (timeline.markers if timeline else [])] + [t['end'] for t in transitions] + [0])  # fmt: skip
        # FMOD's "oneshot": an event that ends on its own (no loop region, looping instrument or sustain).
        loops = any(t['destination'] <= t['start'] and not t['parameters'] and not t['stopping'] for t in transitions)
        loops |= any(self.instruments[pl['instrument']]['loopCount'] != 0 for pl in placements)
        loops |= any(self.instruments[pl['instrument']]['kind'] in (2, 4) for pl in placements)
        loops |= any(self.instruments[pl['instrument']]['kind'] == 3 and
                     not self.events[self.instruments[pl['instrument']]['event']].get('oneshot', True)
                     for pl in placements)  # fmt: skip
        return {
            'banks': [self.banks.index(b) for b in e.banks],
            'bus': self.mixer_bus(p.buses[e.input_bus].parent) if input_bus and input_bus.parent in p.buses else -1,
            'volume': (master.volume if master else 0.0) + (input_bus.volume if input_bus else 0.0),
            'pitch': master.pitch if master else 0.0,
            'volumeRandom': self.randomness(e.master_bus, fb.PROP_VOLUME),
            'pitchRandom': self.randomness(e.master_bus, fb.PROP_PITCH),
            'attack': attack, 'release': release, 'is3D': pan is not None, 'rolloff': rolloff,
            'minDistance': min_distance, 'maxDistance': max_distance,
            'maxInstances': e.max_instances if 0 < e.max_instances < 0x7FFFFFFF else 0,
            'cooldown': e.cooldown, 'priority': e.priority, 'oneshot': not loops, 'length': length,
            'snapshot': -1, 'parameters': params, 'placements': placements, 'markers': markers,
            'transitions': transitions, 'tempos': tempos, 'automation': automation,
        }  # fmt: skip

    def snapshot(self, event: fb.Event):
        """A snapshot event's snapshot: bus volume and pitch overrides (dB, semitones) and its intensity."""
        if event.snapshot in self.snapshot_index:
            return self.snapshot_index[event.snapshot]
        snap = self.p.snapshots[event.snapshot]
        buses, props, values = [], [], []
        for target, prop, value, _ in snap.entries:
            if target in self.p.buses and prop in (fb.PROP_VOLUME, fb.PROP_PITCH):
                buses.append(self.mixer_bus(target))
                props.append(prop)
                values.append(value)
            else:
                self.notes['snapshot entry on an effect or send left out'] += 1
        index = len(self.snapshots)
        self.snapshot_index[event.snapshot] = index
        self.snapshots.append({
            'path': self.path(event.guid), 'priority': snap.priority, 'intensity': snap.intensity / 100.0,
            'buses': buses, 'properties': props, 'values': values,
        })  # fmt: skip
        return index

    # ------------------------------------------------------------ all

    def build(self):
        p = self.p
        # The mixer first, so that a bus's parent comes before it; then every event with a path, the snapshots.
        for guid, path in sorted(p.strings.items(), key=lambda kv: kv[1]):
            if path.startswith('bus:/') and guid in p.buses:
                self.mixer_bus(guid)
        for guid, path in sorted(p.strings.items(), key=lambda kv: kv[1]):
            if guid in p.events and (path.startswith('event:/') or path.startswith('snapshot:/')):
                index = self.event(guid)
                if p.events[guid].snapshot != fb.ZERO:
                    self.events[index]['snapshot'] = self.snapshot(p.events[guid])
        for guid in p.parameters:  # the global ones the game sets by name, and any no event uses
            self.parameter(guid)
        vcas = [{'path': self.path(v.guid), 'guid': fmod_guid(v.guid), 'volume': v.volume,
                 'buses': [self.mixer_bus(b) for b in v.buses if b in p.buses]}
                for v in p.vcas.values()]  # fmt: skip
        return {
            'banks': self.banks, 'events': self.events, 'snapshots': self.snapshots, 'buses': self.buses,
            'vcas': vcas, 'parameters': self.params, 'instruments': self.instruments, 'clips': self.clips,
        }


def mapped_curve(points, value_map):
    """An automation curve in its property's unit: (xs, ys, steps), what the runtime interpolates linearly.

    FMOD keeps a curve's values in the property's control units (a volume curve in fader units, -42 for -80 dB)
    and draws and interpolates the curve in them; the property map turns the value at the cursor into decibels.
    Mapping only the points and interpolating the decibels made a fade from silence far too quiet in between
    (playtest 2026-11-22: the Intro cutscene's music, at LocalSoundFade 0.635 of a -42..0 fader curve, played
    at -29 dB instead of -15 dB, below hearing on the PS Vita). The map is piecewise linear in the control
    units, so a segment comes out exact when it is split where its value crosses one of the map's corners.
    The points' curve shapes are not read (the segments are straight in control units)."""
    if not value_map:
        return [p[0] for p in points], [p[1] for p in points], [p[3] == 3 for p in points]
    corners = [x for x, _ in value_map]
    xs, ys, steps = [], [], []
    for i, (x, raw, _, kind) in enumerate(points):
        xs.append(x)
        ys.append(fb.map_value(value_map, raw))
        steps.append(kind == 3)
        if kind == 3 or i + 1 == len(points):
            continue
        x1, raw1 = points[i + 1][0], points[i + 1][1]
        if x1 <= x or raw1 == raw:
            continue
        lo, hi = min(raw, raw1), max(raw, raw1)
        inner = sorted((c for c in corners if lo < c < hi), reverse=raw1 < raw)
        for c in inner:
            xs.append(x + (x1 - x) * (c - raw) / (raw1 - raw))
            ys.append(fb.map_value(value_map, c))
            steps.append(False)
    return xs, ys, steps


def build_data(game: Path, platform: str):
    rate, stream_min = platform_settings(platform)
    project = fb.Project.from_folder(game_data(game) / 'StreamingAssets')
    for name, expected in (('pitch', fb.PITCH_MAP), ('volume', fb.VOLUME_MAP)):
        if not any(len(m) == len(expected) and all(abs(a - c) + abs(b - d) < 1e-3 for (a, b), (c, d) in
                                                   zip(m, expected, strict=True)) for m in project.maps.values()):  # fmt: skip
            sys.exit(f'No {name} map like fmod_bank.{name.upper()}_MAP in the banks: the bank format changed')
    builder = Builder(project, rate, stream_min)
    data = builder.build()
    named = [e for e in data['events'] if e['path'].startswith('event:/')]
    from common import expect

    expect(len(named), EXPECTED['events'], 'FMOD events read')
    expect(len(data['snapshots']), EXPECTED['snapshots'], 'FMOD snapshots read')
    expect(len(data['parameters']), EXPECTED['parameters'], 'FMOD parameters read')
    expect(len(data['clips']), EXPECTED['clips'], 'FMOD waveforms the events play')
    expect(len(data['vcas']), EXPECTED['vcas'], 'FMOD VCAs read')
    return data, builder.notes


# ---------------------------------------------------------------- clips


def decode_banks(game: Path, banks):
    """{(bank, subsound): WAV} decoded by vgmstream into CLIP_CACHE/<bank>, a whole bank at once, again only when
    the bank changes."""
    folder = game_data(game) / 'StreamingAssets'
    found = {}
    for bank in banks:
        source = folder / f'{bank}.bank'
        stat = source.stat()
        stamp = f'{stat.st_size}:{stat.st_mtime_ns}:{VGMSTREAM.stat().st_size}'
        out = CLIP_CACHE / 'banks' / re.sub(r'[^A-Za-z0-9]+', '', bank)
        record = out / 'stamp.txt'
        if not record.exists() or record.read_text() != stamp:
            if out.exists():
                shutil.rmtree(out)
            out.mkdir(parents=True)
            log(f'FMOD: decoding {bank}.bank with vgmstream')
            # -i: play each once (no loop points); -S 0: every subsong; ?s: its number, from 1.
            subprocess.run([VGMSTREAM, '-i', '-S', '0', '-o', str(out / '?s.wav'), str(source)], check=True,
                           capture_output=True)  # fmt: skip
            record.write_text(stamp)
        for wav in out.glob('*.wav'):
            found[(bank, int(wav.stem) - 1)] = wav
    return found


def read_wav(path: Path):
    """(int16 samples (n, channels), rate) of vgmstream's PCM WAV."""
    data = path.read_bytes()
    fmt, chunk = data.find(b'fmt '), data.find(b'data')
    channels, rate = struct.unpack_from('<HI', data, fmt + 10)
    size = struct.unpack_from('<I', data, chunk + 4)[0]
    pcm = np.frombuffer(data, dtype='<i2', count=size // 2, offset=chunk + 8)
    return pcm.reshape(-1, channels), rate


def write_wav(path: Path, pcm, rate):
    channels = pcm.shape[1]
    body = np.ascontiguousarray(pcm, dtype='<i2').tobytes()
    head = struct.pack('<4sI4s4sIHHIIHH4sI', b'RIFF', 36 + len(body), b'WAVE', b'fmt ', 16, 1, channels, rate,
                       rate * channels * 2, channels * 2, 16, b'data', len(body))  # fmt: skip
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_bytes(head + body)


def halfband():
    """A 63-tap low-pass at a quarter of the rate (Blackman window): for halving 48 kHz to 24 kHz."""
    n = np.arange(63) - 31
    taps = np.sinc(n / 2.0) / 2.0 * np.blackman(63)
    return taps / taps.sum()


def halve(pcm):
    taps = halfband()
    out = []
    for c in range(pcm.shape[1]):
        filtered = np.convolve(pcm[:, c].astype(np.float32), taps, mode='same')
        out.append(filtered[::2])
    return np.clip(np.round(np.stack(out, axis=1)), -32768, 32767).astype(np.int16)


def processed_clips(game: Path, data: dict, platform: str):
    """{clip path: WAV path} of the clips at their data rate, in CLIP_CACHE/<platform>/ (kept when up to date)."""
    decoded = decode_banks(game, sorted({c['bank'] for c in data['clips']}))
    out_root = CLIP_CACHE / platform
    wavs = {}
    for clip in data['clips']:
        source = decoded.get((clip['bank'], clip['subsound']))
        if source is None:
            sys.exit(f'vgmstream decoded no WAV for {clip["bank"]} subsong {clip["subsound"]}')
        target = out_root / f'{clip["path"]}.{clip["rate"]}.wav'
        if not target.exists() or target.stat().st_mtime_ns < source.stat().st_mtime_ns:
            pcm, rate = read_wav(source)
            if len(pcm) != clip['sourceSamples']:
                sys.exit(f'{source}: vgmstream decoded {len(pcm)} frames, the bank says {clip["sourceSamples"]}')
            if clip['rate'] != rate:
                pcm = halve(pcm)
            write_wav(target, pcm, clip['rate'])
        wavs[clip['path']] = target
    return wavs


AUDIO_META = """fileFormatVersion: 2
guid: {guid}
AudioImporter:
  externalObjects: {{}}
  serializedVersion: 6
  defaultSettings:
    loadType: {load_type}
    sampleRateSetting: 0
    sampleRateOverride: 44100
    compressionFormat: {compression}
    quality: {quality}
    conversionMode: 0
  platformSettingOverrides: {{}}
  forceToMono: 0
  normalize: 0
  preloadAudioData: {preload}
  loadInBackground: 0
  ambisonic: 0
  3D: 1
  userData:
  assetBundleName:
  assetBundleVariant:
"""


def clip_meta(clip: dict, platform: str):
    """Streamed clips stream; the others are compressed in memory (HEVAG on the PS Vita, where the builder
    encodes every clip as HEVAG; Vorbis elsewhere) and load when the runtime first asks for them
    (Resources.Load), so preloadAudioData is on for them and off for streams."""
    stream = clip['stream']
    if platform == 'vita':
        load_type, compression, quality = (2, 3, 0.7) if stream else (1, 5, 1)
    else:
        load_type, compression, quality = (2, 1, 0.5) if stream else (1, 1, 0.5)
    return AUDIO_META.format(guid=guid_for('fmod-clip', clip['path']), load_type=load_type,
                             compression=compression, quality=quality, preload=int(not stream)).encode()  # fmt: skip


def fmod_overlay(game: Path, platform: str):
    """The data file and clips in Assets/Resources/FmodData."""
    data, notes = build_data(game, platform)
    for note, count in sorted(notes.items()):
        log(f'FMOD: {note} ({count})')
    wavs = processed_clips(game, data, platform)
    overlay = folder_meta(DATA)
    for folder in sorted({DATA / Path(c['path']).parent for c in data['clips']}):
        overlay.update(folder_meta(folder))
    for clip in data['clips']:
        relative = DATA / f'{clip["path"]}.wav'
        overlay[relative] = wavs[clip['path']]
        overlay[meta_of(relative)] = clip_meta(clip, platform)
    text = json.dumps(data, separators=(',', ':'), sort_keys=True).encode()
    overlay[DATA / 'events.json'] = text
    overlay[meta_of(DATA / 'events.json')] = stable_meta('asset', 'FmodData/events.json', 'TextScriptImporter').encode()
    memory = [c for c in data['clips'] if not c['stream']]
    log(
        f'FMOD: {sum(e["path"].startswith("event:/") for e in data["events"])} events, {len(data["snapshots"])} '
        f'snapshots, {len(data["clips"])} clips ({len(data["clips"]) - len(memory)} streamed; the others '
        f'{sum(c["samples"] * c["channels"] for c in memory) / 2 / 2**20:.0f} MB as HEVAG at most), '
        f'data {len(text) // 1024} KB'
    )
    return overlay


# ---------------------------------------------------------------- the summary


def main():
    import argparse

    from common import default_game

    parser = argparse.ArgumentParser(description=__doc__.split('\n\n')[0])
    parser.add_argument('--game', type=Path, default=None)
    parser.add_argument('--platform', default='vita')
    parser.add_argument('--json', type=Path, help='write the data file here (indented)')
    parser.add_argument('--clips', action='store_true', help='decode and process the clips too')
    args = parser.parse_args()
    game = args.game or default_game()
    data, notes = build_data(game, args.platform)
    for note, count in sorted(notes.items()):
        print(f'note: {note} ({count})')
    events = [e for e in data['events'] if e['path'].startswith('event:/')]
    text = json.dumps(data, separators=(',', ':'), sort_keys=True)
    memory = [c for c in data['clips'] if not c['stream']]
    print(
        f'{len(events)} events ({sum(e["is3D"] for e in events)} 3D, {sum(e["oneshot"] for e in events)} oneshot, '
        f'{len(data["events"]) - len(events) - len(data["snapshots"])} nested), {len(data["snapshots"])} snapshots, '
        f'{len(data["buses"])} mixer buses, {len(data["vcas"])} VCAs, {len(data["parameters"])} parameters, '
        f'{len(data["instruments"])} instruments, {len(data["clips"])} clips ({len(data["clips"]) - len(memory)} '
        f'streamed, {sum(c["samples"] / c["rate"] for c in data["clips"] if c["stream"]):.0f} s; in memory '
        f'{sum(c["samples"] / c["rate"] * c["channels"] for c in memory):.0f} channel-s, '
        f'{sum(c["samples"] * c["channels"] for c in memory) / 2 / 2**20:.0f} MB as HEVAG); data {len(text) // 1024} KB'
    )
    # The most streams one event can play at once (its sync instruments overlapping on the timeline).
    worst = []
    for e in events:
        spans = [(pl['start'], pl['start'] + pl['length']) for pl in e['placements']
                 if data['instruments'][pl['instrument']]['clip'] >= 0
                 and data['clips'][data['instruments'][pl['instrument']]['clip']]['stream']]  # fmt: skip
        most = max((sum(a <= s < b for a, b in spans) for s, _ in spans), default=0)
        worst.append((most, e['path']))
    print('most streams at once in an event:', sorted(worst)[-5:])
    if args.json:
        args.json.write_text(json.dumps(data, indent=1, sort_keys=True), encoding='utf-8')
    if args.clips:
        wavs = processed_clips(game, data, args.platform)
        print(f'{len(wavs)} clips in {CLIP_CACHE / args.platform}')


if __name__ == '__main__':
    if hasattr(sys.stdout, 'reconfigure'):
        sys.stdout.reconfigure(encoding='utf-8')
    main()
