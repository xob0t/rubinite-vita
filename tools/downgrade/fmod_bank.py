"""A reader for Rubinite's FMOD Studio 2.3.8 banks (RIFF "FEV " containers, format version 0x92), enough to
play its events without FMOD, as butcher-vita does for FMOD Studio 1.08 (format 0x50) with the same design
(events.json for a runtime on Unity's audio).

A bank is a RIFF file: "FMT " (the format version twice), a LIST PROJ of object lists and a SND chunk holding
an FSB5 sample bank. Each object list (EVTS, TLNS, WAIS, ...) is a LIST with an LCNT count and one LIST per
object (EVNT, TMLN, WAIT, ...), whose chunks are the object's parts; the first 16 bytes of its head chunk (EVTB,
TLNB, WAIB, ...) are its GUID, and objects name each other by GUID. Automation, curves, property maps and
waveforms are lists of bare chunks (CTRL, CURV, MAP, WAV). The strings bank's STDT chunk is a radix tree from
paths (event:/, bus:/, vca:/, snapshot:/, parameter:/, bank:/) to GUIDs.

The field encodings are 1.08's: little-endian; GUIDs in .NET byte order; FMOD's packed unsigned integer (15
bits, or 31 in two 16-bit words when the first has its top bit); strings as a packed size then UTF-8 bytes;
arrays as a packed count shifted left by one, the low bit set when a packed fixed stride follows (else each item
has its own packed size). The STDT tree reads with 1.08's reader unchanged (all 1091 paths).

How the fields below were identified: by reading the 16 banks against each other and against what the objects
must hold. Counts and values that confirm a reading are given with it; "raw" fields are kept but their meaning
is a guess or unknown. Positions and lengths on a timeline are samples at 48 kHz (FMOD Studio's timeline rate,
whatever the waveforms' rate); volumes are dB, pitches semitones, unless noted. The counts below count an
object once per bank that holds it (185 events are in two banks); the CLI prints the merged counts.

Read, with the evidence:
- Events (EVTB): GUID, snapshot (the SNAB GUID for the 11 snapshots, zero for events), timeline, input bus,
  master bus (as in 1.08), maximum instances (0x7FFFFFFF: none), the event's parameter layouts (PMLO GUIDs),
  priority (1 to 4, mostly 2: FMOD's "medium" default), cooldown (seconds: 0.08 on UI clicks, 0.2 on
  explosions), its tracks (GBUS, a few RBUS: every one is a group or return bus of the event), the 64-bit IDs of
  the preset parameters it uses (37 distinct, as many as the parameter:/ paths) and minimum and maximum distance
  (1 and 20 on 1153 of 1171, FMOD's defaults). Raw: two flag words and two small fields after the maximum
  instances (one is probably the stealing mode). The parse ends exactly at the chunk's end in every event.
- Timelines (TLNB): two placement lists of (instrument, start, length): the first holds async instruments (every
  event, scatterer and command instrument, plus the looping ambiences), the second sync ones (1451 of the 1481
  waveform instruments placed; FMOD's default is sync); a third list that is empty everywhere; markers (GUID,
  position, name, length): a named marker has length 0, a loop region has no name and a length (TitleMenu's
  regions end where their loop transitions sit); tempo markers (GUID, beats per bar, beat unit, position, BPM:
  4/4 at 120 and 50 BPM). The timeline's CTRO lists the automation it drives.
- Transitions (TRNS/TRAN): TRNB is GUID, destination (a marker or region GUID), start, end (equal for a
  transition marker and for a loop region's own jump), a condition program, quantization (unit, count; 7 are
  quantized), chance in percent, a kind word (2 on loop regions' jumps, 1 on transition markers, 0 on transition
  regions and on any transition with a transition timeline; one transition has 4). The condition program is a
  byte size and a list of 32-bit opcodes: 0x11 is a parameter condition (parameter GUID, a raw flag word, minimum
  and maximum), 0x02 with an operand and 0x30 join two conditions (read as AND: FMOD ANDs conditions), and 0x03
  stands alone on 3 transitions (two copies of one music event's region that jumps to an "end" marker, and one
  loop in FireRipple): probably the "event is stopping" condition, not confirmed. TRTL, the transition timeline
  (95 transitions): its length, placements as in TLNB (instruments on one of them only), two lengths (read as
  the fade out and fade in) and two lists of (bus, curve) per track: in the first every curve goes from 1 to 0
  (the source's fade-out), in the second from 0 to 1 (the destination's fade-in).
- Instruments: WAIB (GUID, waveform), MUIB with PLST (selection mode, a raw word, entries of (instrument, weight
  in percent): two entries 50/50, eleven at 9.09), SPIB scatterers (a raw count, a raw word, spawn interval
  minimum and maximum in seconds, a raw word, spawn rate in percent, scatter distances; 11 of them), EVIB event
  instruments (the event played, the intensity in percent when it is a snapshot: 65 of the 90 are snapshot
  instruments; parameter mappings), CMDB command instruments (a command type and its target event; 2, both on
  one event). INST, shared by all: owner (the timeline, zero on a parameter sheet), volume, pitch, loop count (-1
  loops forever, 0 plays once), a flag (1 on 64 snapshot instruments and 8 async looping waveforms, as
  'cut' in raw: probably FMOD's Cut, unconfirmed), probability (percent; 50 on 2), trigger delay minimum and maximum
  (ms), maximum voices, output track (a 24-byte reference: GUID, channel layout, -1, as on bus heads), trim (the
  samples cut from the waveform's start: trim plus region length is the waveform's length to the sample on 1435
  waveform instruments), start offset (percent, applied when triggered) and a trigger condition program (as a
  transition's; the instruments on parameter sheets hold their parameter range there).
- Parameters (PRMB): GUID, flags (1 global: TalkSoundVolume, Focusing, BGMVolumeForTransition and
  RubyMovementType, which the game sets on the Studio system; 8 discrete; 0x20 labeled; 0x10 built-in), type (1
  for the built-in distance parameters), name, minimum, maximum, default, seek speed (0 everywhere), labels.
  PMLB, a parameter layout: GUID, parameter, the instruments on that parameter's sheet, a raw word.
- Automation: CTRL is GUID, target (instrument, bus, effect, modulator), curve (its own GUID), property index;
  its source is the timeline or parameter layout whose CTRO lists it. CURV points are (x, y, shape, kind): x a
  timeline position (integer) or a parameter value (float), kind 3 a step (on discrete parameters). PROP, per
  object and property: index, type, a flag (1 when the map is the fader's), the MAP that turns the curve's
  values into the property's unit, the property's controllers and modulators. Property indexes: 0 volume and 1
  pitch (fader and pitch maps; the fader map is 1.08's VOLUME_MAP, the pitch map is now two points, -1..1 to
  -24..24 semitones), 3 a snapshot's intensity (0..1 to percent; on EVIT and SNAP), 4 an instrument's fade (0..1,
  on 588 controllers: the fade-in and fade-out curves at a region's edges), 11 start offset, 1000 + n an effect's
  parameter n. Raw: 5, 6, 7 (multi instruments), 22 (scatterer), 13 (a modulator), 2 (parameters).
- Modulators (MODB): a 16-bit word, GUID, owner, property, kind, then by kind: 1 random (its amount, in the
  property's unit: dB, semitones; how FMOD centres it is not read), 0 AHDSR (initial, peak and sustain levels,
  attack, hold, decay and release times in ms, three curve shapes, final level). Kinds 3 and 4 (an LFO and a
  side-chain or envelope, 60 in all) are kept raw.
- Buses: the head (IBSB, GBSB, MBSB, RBSB: GUID, a 24-byte reference to the parent bus, as in 1.08) and BUS: a
  raw word, channel layout, two effect lists (pre- and post-fader by position), volume, pitch (4 event master
  buses at 0.3), VCAs, and per-effect channel layouts. Effects: BEFB (GUID, FMOD.DSP_TYPE) with PMEF parameters
  (1.08's encoding; the panner has DSP_PAN's 24 parameters), SEFB sends (GUID, return bus, level), SCEF side-chain
  (raw). VCAB: GUID, the buses it controls, volume.
- Snapshots (SNAB): GUID, priority, entries (a raw word, target bus or effect, property, value: volume in dB,
  1000 + n an effect parameter), the intensity (percent).
- Waveforms (WAV): GUID, a raw word, the FSB5 subsong index (from 0) and the loading mode (2 streams, as in
  1.08; 0 and 1 load into memory). Every waveform an instrument plays is in the same bank's FSB5.
- FSB5 (in SND, after alignment padding): the 1.08 reader works as is: codec 15 (FMOD's Vorbis), the subsongs'
  rate, channels, sample count and name.

Skipped: the bank's HASH, PLAT, SNDH, MUTE, REFI and DEL chunks; EFFB (the 20 bytes every effect has); the
remaining raw words named above; the 64-bit parameter IDs' link to the parameters (events reach their
parameters through layouts and conditions by GUID, so nothing needs it). Lists empty in every Rubinite bank
(PRTS, PEFX, SSFX, PRIS, EFIS, SLNS, LWVS) are not read: read_bank records any that is not empty in
Bank.unknown, and the CLI lists them.

Events and parameters are in more than one bank when the project assigned them to several (185 events: Master
with Memory or Queen&King); they are the same objects under the same GUIDs. Project.from_folder keeps the first
copy of each and lists the banks of every event.

Run as a script (uv run tools/downgrade/fmod_bank.py), it prints a summary across all banks, the events with
timeline features the reader does not understand or the runtime would need beyond Butcher's, checks that every
waveform an instrument plays resolves to a subsong, and decodes a few subsongs with vgmstream into
work/fmod-clips/ to compare their sample counts with the FSB5's."""

import itertools
import struct
import sys
import uuid
from collections import Counter
from dataclasses import dataclass, field
from pathlib import Path

TIMELINE_RATE = 48000
FORMAT_VERSION = 0x92
ZERO = bytes(16)
# FSB5's sample rate codes (the rate is in the mode bits unless an extra chunk overrides it).
FSB_RATES = {1: 8000, 2: 11000, 3: 11025, 4: 16000, 5: 22050, 6: 24000, 7: 32000, 8: 44100, 9: 48000}
# FMOD.DSP_TYPE (FMOD 2.03), for the effects found in the banks.
DSP_NAMES = {3: 'lowpass', 5: 'highpass', 6: 'echo', 7: 'fader', 8: 'flange', 9: 'distortion', 11: 'limiter',
             13: 'pitch shift', 18: 'compressor', 19: 'SFX reverb', 20: 'lowpass simple', 22: 'tremolo',
             26: 'highpass simple', 27: 'panner', 28: 'three-band EQ', 30: 'loudness meter', 35: 'object panner',
             36: 'multiband EQ'}  # fmt: skip
DSP_PAN, DSP_OBJECTPAN = 27, 35
# Property indexes (PROP, CTRL, MODB, SNAB).
PROP_VOLUME, PROP_PITCH, PROP_INTENSITY, PROP_FADE, PROP_START_OFFSET = 0, 1, 3, 4, 11
PROP_EFFECT = 1000  # + the effect's parameter index
PROP_NAMES = {PROP_VOLUME: 'volume (a send: level)', PROP_PITCH: 'pitch'}
# The fader map (automation and snapshot values to dB; -42 is silence) and the pitch map, as found in the banks.
VOLUME_MAP = [(-42.0, -80.0), (-39.0, -60.0), (-36.0, -50.0), (-32.0, -40.0), (-27.0, -30.0), (-20.0, -20.0),
              (-10.0, -10.0), (0.0, 0.0), (10.0, 10.0)]  # fmt: skip
PITCH_MAP = [(-1.0, -24.0), (1.0, 24.0)]
SILENCE_DB = -80.0
# Parameter flags (PRMB).
PARAM_GLOBAL, PARAM_DISCRETE, PARAM_BUILTIN, PARAM_LABELED = 0x1, 0x8, 0x10, 0x20
# Condition program opcodes (TRNB, INST).
OP_PARAMETER, OP_JOIN, OP_UNKNOWN_3, OP_AND = 0x11, 0x02, 0x03, 0x30
# Modulator kinds (MODB).
MOD_AHDSR, MOD_RANDOM = 0, 1
# Object lists the reader reads, and the ones it expects empty.
READ_LISTS = {b'IBSS', b'GBSS', b'RBSS', b'MBSS', b'BEFX', b'SEFX', b'SCFX', b'VCAS', b'EVTS', b'TLNS', b'PMLS',
              b'PRMS', b'CTRS', b'CRVS', b'MPGS', b'MUIS', b'SPIS', b'EVIS', b'WAIS', b'CMDS', b'WAVS', b'SNAS',
              b'MODS'}  # fmt: skip
EMPTY_LISTS = {b'PRTS', b'PEFX', b'SSFX', b'PRIS', b'EFIS', b'SLNS', b'LWVS'}


def guid_text(raw: bytes) -> str:
    return str(uuid.UUID(bytes_le=bytes(raw)))


class Reader:
    """Little-endian fields of one chunk body, read in order."""

    def __init__(self, data: bytes, at: int = 0, end: int | None = None):
        self.data, self.at = data, at
        self.end = len(data) if end is None else end

    def take(self, fmt):
        values = struct.unpack_from('<' + fmt, self.data, self.at)
        self.at += struct.calcsize('<' + fmt)
        return values if len(values) > 1 else values[0]

    def guid(self):
        self.at += 16
        return bytes(self.data[self.at - 16 : self.at])

    def packed(self):
        """FMOD's packed unsigned integer: 15 bits, or 31 in two words when the first has its top bit."""
        low = self.take('H')
        return (low & 0x7FFF) | (self.take('H') << 15) if low & 0x8000 else low

    def string(self):
        size = self.packed()
        self.at += size
        return bytes(self.data[self.at - size : self.at]).decode('utf-8')

    def array(self, read_item):
        """An array: its count shifted left, the low bit set when a fixed stride follows; without one each
        item has its own size (an empty array has no stride). Each item is read by a reader bounded to it."""
        raw = self.packed()
        stride = self.packed() if raw & 1 and raw >> 1 else None
        items = []
        for _ in range(raw >> 1):
            size = stride if stride is not None else self.packed()
            items.append(read_item(Reader(self.data, self.at, self.at + size)))
            self.at += size
        return items

    def rest(self):
        return bytes(self.data[self.at : self.end])


def chunks(data: bytes, start: int, end: int):
    at = start
    while at + 8 <= end:
        cid = bytes(data[at : at + 4])
        size = struct.unpack_from('<I', data, at + 4)[0]
        yield cid, at + 8, at + 8 + size
        at += 8 + size + (size & 1)


def list_body(data, start, end):
    """A LIST's chunks by id: {id: body} for single chunks, {kind: [body, ...]} for inner LISTs and PROP chunks
    (inside PRPS) as a list."""
    found = {b'PROP': []}
    for cid, s, e in chunks(data, start, end):
        if cid == b'LIST':
            kind = bytes(data[s : s + 4])
            inner = list_body(data, s + 4, e)
            if kind == b'PRPS':
                found[b'PROP'] += inner[b'PROP']
            else:
                found.setdefault(kind, []).append(inner)
        elif cid == b'PROP':
            found[b'PROP'].append(bytes(data[s:e]))
        else:
            found[cid] = bytes(data[s:e])
    return found


# ---------------------------------------------------------------- objects


@dataclass
class Subsound:
    """A waveform of the bank's FSB5."""

    index: int
    name: str
    rate: int
    channels: int
    samples: int


@dataclass
class Waveform:
    guid: bytes
    bank: str
    subsound: int
    mode: int  # 2 streams; 0 and 1 load into memory
    raw: int

    @property
    def stream(self):
        return self.mode == 2


@dataclass
class Condition:
    """A condition program (transitions, instrument triggers): ops as ('parameter', GUID, flags, minimum,
    maximum), ('join', operand), ('and',) or ('unknown', opcode)."""

    ops: list

    def parameters(self):
        """[(parameter GUID, minimum, maximum)] when the program is parameter conditions joined by AND, else
        None (an opcode the reader does not understand)."""
        if any(op[0] == 'unknown' for op in self.ops):
            return None
        return [(op[1], op[3], op[4]) for op in self.ops if op[0] == 'parameter']


@dataclass
class Prop:
    """An object's property: its value map, automation (CTRL GUIDs) and modulators (MODU GUIDs)."""

    index: int
    kind: int
    fader: bool
    map: bytes
    controllers: list
    modulators: list


@dataclass
class Instrument:
    guid: bytes
    kind: str  # single, multi, scatterer, event, command
    owner: bytes  # the timeline it sits on; ZERO on a parameter sheet or inside a playlist
    volume: float
    pitch: float
    loop_count: int  # -1 loops forever, 0 plays once
    probability: float  # percent
    delay: tuple  # trigger delay (minimum, maximum), ms
    max_voices: int  # 0x7FFFFFFF: no limit
    bus: bytes  # the track it plays on
    channels: int  # the output's channel layout code
    trim: int  # samples cut from the waveform's start
    start_offset: float  # percent, when triggered
    trigger: Condition
    raw: dict
    waveform: bytes = ZERO  # single
    playlist: list = field(default_factory=list)  # multi and scatterer: (instrument GUID, weight)
    playlist_mode: int = 0
    event: bytes = ZERO  # event instrument: the event it plays (or the snapshot)
    intensity: float = 100.0  # event instrument on a snapshot: percent
    parameter_map: list = field(default_factory=list)  # event instrument: (raw, parameter GUID, raw)
    scatter: dict = field(default_factory=dict)
    command: tuple = ()  # (type, target GUID)
    props: dict = field(default_factory=dict)

    @property
    def loop(self):
        return self.loop_count != 0


@dataclass
class Placement:
    instrument: bytes
    start: int
    length: int
    asynchronous: bool


@dataclass
class Marker:
    """A named marker (length 0) or a loop region (no name, a length)."""

    guid: bytes
    position: int
    name: str
    length: int

    @property
    def region(self):
        return self.length > 0


@dataclass
class TransitionTimeline:
    length: int
    placements: list
    fade_out: int
    fade_in: int
    fade_out_curves: list  # (bus, curve)
    fade_in_curves: list
    raw: bytes


@dataclass
class Transition:
    """Logic on a timeline: a point (start == end) or a region that jumps to a destination marker or region
    while its condition holds. A loop region's jump is a point at the region's end, to the region."""

    guid: bytes
    destination: bytes
    start: int
    end: int
    condition: Condition
    quantization: tuple  # (unit, count); (0, 0) is none
    chance: float  # percent
    kind: int  # 2 loop region, 1 transition marker, 0 region or with a transition timeline (raw)
    timeline: TransitionTimeline | None


@dataclass
class Tempo:
    position: int
    bpm: float
    upper: int
    lower: int


@dataclass
class Timeline:
    guid: bytes
    placements: list
    markers: list
    transitions: list
    tempos: list
    controllers: list  # CTRL GUIDs it drives
    unknown: list  # the third placement list, empty everywhere


@dataclass
class Parameter:
    guid: bytes
    name: str
    flags: int
    kind: int  # 1: built-in distance
    minimum: float
    maximum: float
    default: float
    seek_speed: float
    labels: list

    @property
    def is_global(self):
        return bool(self.flags & PARAM_GLOBAL)


@dataclass
class Layout:
    """An event's use of a parameter: the instruments on its sheet and the automation it drives."""

    guid: bytes
    parameter: bytes
    instruments: list
    controllers: list
    raw: int


@dataclass
class Controller:
    """Automation: a property of an object as a curve of a timeline's position or a parameter."""

    guid: bytes
    target: bytes
    curve: bytes
    prop: int
    source: bytes = ZERO  # timeline or layout GUID


@dataclass
class Modulator:
    guid: bytes
    owner: bytes
    prop: int
    kind: int
    values: dict
    raw: bytes


@dataclass
class Bus:
    """A bus: a mixer group or return (with a path), an event's master or input bus, or a track in an event."""

    guid: bytes
    kind: str  # IBSB, GBSB, MBSB, RBSB
    parent: bytes
    channels: int
    effects: list  # GUIDs, pre-fader then post-fader
    prefader: int  # how many of effects are pre-fader
    volume: float
    pitch: float
    vcas: list
    raw: int


@dataclass
class Effect:
    guid: bytes
    kind: str  # dsp, send, sidechain
    dsp: int  # FMOD.DSP_TYPE, -1 for a send, -2 for a side-chain
    params: list
    send_to: bytes = ZERO
    level: float = 0.0


@dataclass
class Vca:
    guid: bytes
    buses: list
    volume: float


@dataclass
class Event:
    guid: bytes
    snapshot: bytes
    timeline: bytes
    input_bus: bytes
    master_bus: bytes
    max_instances: int
    layouts: list
    priority: int
    cooldown: float
    tracks: list
    parameter_ids: list
    min_distance: float
    max_distance: float
    raw: dict
    banks: list = field(default_factory=list)


@dataclass
class Snapshot:
    guid: bytes
    priority: int
    entries: list  # (target GUID, property, value, raw)
    intensity: float
    raw: bytes


@dataclass
class Bank:
    name: str
    guid: bytes
    subsounds: list
    codec: int
    events: dict = field(default_factory=dict)
    timelines: dict = field(default_factory=dict)
    instruments: dict = field(default_factory=dict)
    waveforms: dict = field(default_factory=dict)
    buses: dict = field(default_factory=dict)
    effects: dict = field(default_factory=dict)
    vcas: dict = field(default_factory=dict)
    parameters: dict = field(default_factory=dict)
    layouts: dict = field(default_factory=dict)
    controllers: dict = field(default_factory=dict)
    curves: dict = field(default_factory=dict)
    maps: dict = field(default_factory=dict)
    modulators: dict = field(default_factory=dict)
    snapshots: dict = field(default_factory=dict)
    props: dict = field(default_factory=dict)  # {object GUID: {index: Prop}}
    strings: dict = field(default_factory=dict)
    unknown: list = field(default_factory=list)  # lists the reader does not read that have objects


# ---------------------------------------------------------------- readers


def read_strings(stdt: bytes):
    """{GUID: path} from a STDT radix tree: nodes (an edge's offset in the character pool with its first
    character; their first child or the leaf's GUID index), the GUIDs, the pool, each GUID's leaf node and each
    node's parent. A path is its leaf's edges up to the root."""
    r = Reader(stdt)
    if r.take('I') != 1:
        raise ValueError('STDT: not a radix tree')
    nodes = r.array(lambda n: n.take('II'))
    guids = r.array(lambda n: n.guid())
    size = r.packed()
    pool = bytes(r.data[r.at : r.at + size])
    r.at += size

    def u24s():
        count = r.packed()
        values = [int.from_bytes(r.data[r.at + 3 * i : r.at + 3 * i + 3], 'little') for i in range(count)]
        r.at += 3 * count
        return values

    leaves, parents = u24s(), u24s()
    paths = {}
    for guid, leaf in zip(guids, leaves, strict=True):
        parts, node = [], leaf
        while node not in (0, 0xFFFFFF):
            offset = nodes[node][0] & 0xFFFFFF
            if offset != 0xFFFFFF:
                parts.append(pool[offset : pool.index(0, offset)].decode('utf-8'))
            node = parents[node]
        paths[guid] = ''.join(reversed(parts))
    return paths


def read_fsb5(data: bytes, start: int, end: int):
    """The subsounds of the FSB5 in a SND chunk, and its codec (15: FMOD's custom Vorbis)."""
    at = data.index(b'FSB5', start, end)
    _, version, count, headers, _names, _size, codec = struct.unpack_from('<4sIIIIII', data, at)
    pos = at + (0x3C if version == 1 else 0x40)
    subsounds = []
    for index in range(count):
        mode = struct.unpack_from('<Q', data, pos)[0]
        pos += 8
        more, rate = mode & 1, FSB_RATES[(mode >> 1) & 0xF]
        channels, samples = ((mode >> 5) & 1) + 1, (mode >> 34) & 0x3FFFFFFF
        while more:
            word = struct.unpack_from('<I', data, pos)[0]
            more, size, kind = word & 1, (word >> 1) & 0xFFFFFF, (word >> 25) & 0x7F
            if kind == 1:
                channels = data[pos + 4]
            elif kind == 2:
                rate = struct.unpack_from('<I', data, pos + 4)[0]
            pos += 4 + size
        subsounds.append(Subsound(index, '', rate, channels, samples))
    names = at + (0x3C if version == 1 else 0x40) + headers
    for index, subsound in enumerate(subsounds):
        name_at = names + struct.unpack_from('<I', data, names + 4 * index)[0]
        subsound.name = data[name_at : data.index(0, name_at)].decode('utf-8')
    return subsounds, codec


def read_params(body: bytes):
    """An effect's parameters (PMEF): a count, then per parameter its type (0 float, 1 int, 2 bool, 3 data with a
    16-bit size), then its value (a bool in one byte)."""
    r = Reader(body)
    values = []
    for _ in range(r.take('I')):
        kind = r.take('I')
        if kind == 0:
            values.append(r.take('f'))
        elif kind == 1:
            values.append(r.take('i'))
        elif kind == 2:
            values.append(bool(r.take('B')))
        elif kind == 3:
            size = r.take('H')
            r.at += size
            values.append(None)
        else:
            raise ValueError(f'PMEF: parameter type {kind}')
    return values


def read_condition(r: Reader):
    """A condition program: its byte size, then 32-bit opcodes, a parameter condition with its operands."""
    size = r.take('I')
    end = r.at + size
    ops = []
    while r.at < end:
        word = r.take('I')
        op = word & 0xFF
        if op == OP_PARAMETER:
            parameter = r.guid()
            flags, low, high = r.take('Iff')
            ops.append(('parameter', parameter, flags, low, high))
        elif op == OP_JOIN:
            ops.append(('join', word >> 8))
        elif op == OP_AND:
            ops.append(('and',))
        else:
            ops.append(('unknown', word))
    r.at = end
    return Condition(ops)


def read_reference(r: Reader):
    """A 24-byte reference (bus parents, instrument outputs): packed size, GUID, channel layout, -1."""
    if r.packed() != 24:
        raise ValueError('bus reference: unexpected size')
    guid = r.guid()
    channels, _ = r.take('Ii')
    return guid, channels


def read_inst(body: bytes):
    """INST, shared by every instrument kind (the module's docstring lists the fields)."""
    r = Reader(body)
    owner = r.guid()
    volume, pitch, loop_count, flag28, raw32, probability, delay_min, delay_max = r.take('ffiIIfff')
    r.at = 72
    raw72, raw76, max_voices = r.take('fIi')
    bus, channels = read_reference(r)
    raw110, trim, start_offset, raw122 = r.take('IIfI')
    trigger = read_condition(r)
    raw = {'cut': flag28, 'raw32': raw32, 'raw72': raw72, 'raw76': raw76, 'raw110': raw110, 'raw122': raw122}
    return {'owner': owner, 'volume': volume, 'pitch': pitch, 'loop_count': loop_count, 'probability': probability,
            'delay': (delay_min, delay_max), 'max_voices': max_voices, 'bus': bus, 'channels': channels,
            'trim': trim, 'start_offset': start_offset, 'trigger': trigger, 'raw': raw}  # fmt: skip


def read_props(entry):
    """{index: Prop} from an object's PRPS list."""
    found = {}
    for body in entry.get(b'PROP', []):
        r = Reader(body)
        index, kind, fader = r.take('IHH')
        value_map = r.guid()
        controllers = r.array(lambda x: x.guid())
        modulators = r.array(lambda x: x.guid())
        found[index] = Prop(index, kind, bool(fader), value_map, controllers, modulators)
    return found


def read_placements(r: Reader, asynchronous):
    return r.array(lambda x: Placement(x.guid(), *x.take('II'), asynchronous))


def read_marker(r: Reader):
    guid, position = r.guid(), r.take('I')
    return Marker(guid, position, r.string(), r.take('I'))


def read_transition_timeline(body: bytes):
    r = Reader(body)
    length = r.take('I')
    placements = read_placements(r, True) + read_placements(r, False)
    r.array(lambda x: x.rest())
    fade_out, fade_in = r.take('II')
    fade_out_curves = r.array(lambda x: (x.guid(), x.guid()))
    fade_in_curves = r.array(lambda x: (x.guid(), x.guid()))
    return TransitionTimeline(length, placements, fade_out, fade_in, fade_out_curves, fade_in_curves, r.rest())


def read_modulator(body: bytes):
    r = Reader(body)
    r.take('H')
    guid, owner = r.guid(), r.guid()
    prop, kind = r.take('II')
    values = {}
    if kind == MOD_RANDOM and len(body) == 54:
        r.at = 50
        values['amount'] = r.take('f')
    elif kind == MOD_AHDSR and len(body) == 94:
        r.at = 50
        names = ('initial', 'peak', 'sustain', 'attack', 'hold', 'decay', 'release', 'attack_shape', 'decay_shape',
                 'release_shape', 'final')  # fmt: skip
        values = dict(zip(names, r.take('f' * len(names)), strict=True))
    return Modulator(guid, owner, prop, kind, values, body[42:])


def read_bank(path: Path) -> Bank:
    data = path.read_bytes()
    if data[:4] != b'RIFF' or data[8:12] != b'FEV ':
        raise ValueError(f'{path}: not an FMOD Studio bank')
    top = {cid: (s, e) for cid, s, e in chunks(data, 12, len(data))}
    version = struct.unpack_from('<I', data, top[b'FMT '][0])[0]
    if version != FORMAT_VERSION:
        raise ValueError(f'{path}: bank format {version:#x}, the reader knows {FORMAT_VERSION:#x}')
    proj_start, proj_end = top[b'LIST']
    proj = list_body(data, proj_start + 4, proj_end)
    subsounds, codec = read_fsb5(data, *top[b'SND ']) if b'SND ' in top else ([], 0)
    bank = Bank(path.stem, proj[b'BNKI'][:16], subsounds, codec)
    if proj.get(b'STDT'):
        bank.strings = read_strings(proj[b'STDT'])

    def items(list_kind, item_kind):
        for group in proj.get(list_kind, []):
            yield from group.get(item_kind, [])

    for cid, s, e in chunks(data, proj_start + 4, proj_end):
        if cid != b'LIST':
            continue
        kind = bytes(data[s : s + 4])
        if kind in (b'CTRS', b'CRVS', b'MPGS', b'WAVS'):
            read_flat_list(bank, data, s + 4, e)
        elif kind not in READ_LISTS:
            count = sum(1 for inner, _, _ in chunks(data, s + 4, e) if inner != b'LCNT')
            if count:
                bank.unknown.append(f'{kind.decode()} ({count} objects)')

    def remember_props(guid, entry):
        props = read_props(entry)
        if props:
            bank.props[guid] = props

    for list_kind, item, head in (
        (b'IBSS', b'IBUS', b'IBSB'),
        (b'GBSS', b'GBUS', b'GBSB'),
        (b'MBSS', b'MBUS', b'MBSB'),
        (b'RBSS', b'RBUS', b'RBSB'),
    ):
        for entry in items(list_kind, item):
            r = Reader(entry[head])
            guid = r.guid()
            parent, _ = read_reference(r)
            b = Reader(entry[b'BUS '])
            raw, channels = b.take('II')
            pre = b.array(lambda x: x.guid())
            post = b.array(lambda x: x.guid())
            b.packed()
            volume, pitch = b.take('ff')
            vcas = b.array(lambda x: x.guid())
            bank.buses[guid] = Bus(guid, head.decode(), parent, channels, pre + post, len(pre), volume, pitch, vcas,
                                   raw)  # fmt: skip
            remember_props(guid, entry)
    for entry in items(b'BEFX', b'BEFF'):
        r = Reader(entry[b'BEFB'])
        guid = r.guid()
        bank.effects[guid] = Effect(guid, 'dsp', r.take('I'), read_params(entry[b'PMEF']))
        remember_props(guid, entry)
    for entry in items(b'SEFX', b'SEFF'):
        r = Reader(entry[b'SEFB'])
        guid, send_to = r.guid(), r.guid()
        bank.effects[guid] = Effect(guid, 'send', -1, [], send_to, r.take('f'))
        remember_props(guid, entry)
    for entry in items(b'SCFX', b'SCFF'):
        guid = entry[b'SCEF'][:16]
        bank.effects[guid] = Effect(guid, 'sidechain', -2, [])
    for entry in items(b'VCAS', b'VCA '):
        r = Reader(entry[b'VCAB'])
        guid = r.guid()
        buses = r.array(lambda x: x.guid())
        r.packed()
        bank.vcas[guid] = Vca(guid, buses, r.take('f'))
    for entry in items(b'EVTS', b'EVNT'):
        r = Reader(entry[b'EVTB'])
        guid, snapshot, timeline, input_bus, master_bus = (r.guid() for _ in range(5))
        max_instances, flags, raw88, raw89 = r.take('iIBI')
        layouts = r.array(lambda x: x.guid())
        raw97, raw101, priority, cooldown, flags2 = r.take('IIIfI')
        tracks = r.array(lambda x: x.guid())
        parameter_ids = r.array(lambda x: x.take('Q'))
        r.array(lambda x: x.rest())
        min_distance, max_distance = r.take('ff')
        raw = {'flags': flags, 'raw88': raw88, 'raw89': raw89, 'raw97': raw97, 'raw101': raw101, 'flags2': flags2}
        bank.events[guid] = Event(guid, snapshot, timeline, input_bus, master_bus, max_instances, layouts, priority,
                                  cooldown, tracks, parameter_ids, min_distance, max_distance, raw,
                                  [bank.name])  # fmt: skip
        remember_props(guid, entry)
    for entry in items(b'SNAS', b'SNAP'):
        r = Reader(entry[b'SNAB'])
        guid = r.guid()
        priority = r.take('I')

        def change(x):
            raw = x.take('I')
            target = x.guid()
            prop, value = x.take('If')
            return target, prop, value, raw

        entries = r.array(change)
        r.take('BI')
        bank.snapshots[guid] = Snapshot(guid, priority, entries, r.take('f'), entry[b'SNAB'])
        remember_props(guid, entry)
    for entry in items(b'TLNS', b'TMLN'):
        r = Reader(entry[b'TLNB'])
        guid = r.guid()
        placements = read_placements(r, True) + read_placements(r, False)
        unknown = r.array(lambda x: x.rest())
        markers = r.array(read_marker)

        def tempo(x):
            x.guid()
            upper, lower, position, bpm = x.take('IIIf')
            return Tempo(position, bpm, upper, lower)

        tempos = r.array(tempo)
        transitions = []
        for group in entry.get(b'TRNS', []):
            for tran in group.get(b'TRAN', []):
                t = Reader(tran[b'TRNB'])
                tguid, destination = t.guid(), t.guid()
                start, end = t.take('II')
                condition = read_condition(t)
                unit, count, chance, kind = t.take('IIfI')
                timeline = read_transition_timeline(tran[b'TRTL']) if tran.get(b'TRTL') else None
                transitions.append(Transition(tguid, destination, start, end, condition, (unit, count), chance, kind,
                                              timeline))  # fmt: skip
        controllers = Reader(entry[b'CTRO']).array(lambda x: x.guid())
        bank.timelines[guid] = Timeline(guid, placements, markers, transitions, tempos, controllers, unknown)
    for entry in items(b'PRMS', b'PARM'):
        r = Reader(entry[b'PRMB'])
        guid = r.guid()
        flags, kind = r.take('II')
        name = r.string()
        minimum, maximum, default, seek = r.take('ffff')
        labels = r.array(lambda x: x.string())
        bank.parameters[guid] = Parameter(guid, name, flags, kind, minimum, maximum, default, seek, labels)
        remember_props(guid, entry)
    for entry in items(b'PMLS', b'PMLO'):
        r = Reader(entry[b'PMLB'])
        guid, parameter = r.guid(), r.guid()
        instruments = r.array(lambda x: x.guid())
        controllers = Reader(entry[b'CTRO']).array(lambda x: x.guid())
        bank.layouts[guid] = Layout(guid, parameter, instruments, controllers, r.take('I'))
    read_instruments(bank, items, remember_props)
    for timeline in bank.timelines.values():
        for guid in timeline.controllers:
            if guid in bank.controllers:
                bank.controllers[guid].source = timeline.guid
    for layout in bank.layouts.values():
        for guid in layout.controllers:
            if guid in bank.controllers:
                bank.controllers[guid].source = layout.guid
    for entry in items(b'MODS', b'MODU'):
        modulator = read_modulator(entry[b'MODB'])
        bank.modulators[modulator.guid] = modulator
    return bank


def read_instruments(bank, items, remember_props):
    """The instrument lists: waveform, multi, scatterer, event and command instruments."""

    def add(entry, inst):
        inst.props = read_props(entry)
        bank.instruments[inst.guid] = inst
        remember_props(inst.guid, entry)

    for entry in items(b'WAIS', b'WAIT'):
        r = Reader(entry[b'WAIB'])
        guid, waveform = r.guid(), r.guid()
        add(entry, Instrument(guid, 'single', **read_inst(entry[b'INST']), waveform=waveform))
    for list_kind, item, head, kind in ((b'MUIS', b'MUIT', b'MUIB', 'multi'), (b'SPIS', b'SPIT', b'SPIB', 'scatterer')):
        for entry in items(list_kind, item):
            r = Reader(entry[head])
            guid = r.guid()
            p = Reader(entry[b'PLST'])
            mode, _ = p.take('II')
            playlist = p.array(lambda x: (x.guid(), x.take('f')))
            inst = Instrument(guid, kind, **read_inst(entry[b'INST']), playlist=playlist, playlist_mode=mode)
            if kind == 'scatterer':
                names = ('count', 'raw20', 'interval_min', 'interval_max', 'raw32', 'spawn_rate', 'distance_min',
                         'distance_max')  # fmt: skip
                inst.scatter = dict(zip(names, r.take('IIffIfff'), strict=True))
            add(entry, inst)
    for entry in items(b'EVIS', b'EVIT'):
        r = Reader(entry[b'EVIB'])
        guid, event = r.guid(), r.guid()
        intensity = r.take('f')
        mapping = r.array(lambda x: (x.take('I'), x.guid(), x.take('I')))
        add(entry, Instrument(guid, 'event', **read_inst(entry[b'INST']), event=event, intensity=intensity,
                              parameter_map=mapping))  # fmt: skip
    for entry in items(b'CMDS', b'CMDI'):
        r = Reader(entry[b'CMDB'])
        guid = r.guid()
        command = r.take('I'), r.guid()
        add(entry, Instrument(guid, 'command', **read_inst(entry[b'INST']), command=command))


def read_flat_list(bank: Bank, data: bytes, start: int, end: int):
    """The lists of bare chunks (no LIST per item): automation, curves, property maps, waveforms."""
    for cid, s, e in chunks(data, start, end):
        r = Reader(data[s:e])
        if cid == b'CTRL':
            guid, target, curve = r.guid(), r.guid(), r.guid()
            bank.controllers[guid] = Controller(guid, target, curve, r.take('I'))
        elif cid == b'CURV':
            guid, _ = r.guid(), r.guid()

            def point(x):
                raw = x.take('I')
                x.at -= 4
                as_float = x.take('f')
                value, shape, kind = x.take('ffI')
                return raw, as_float, value, shape, kind

            bank.curves[guid] = r.array(point)
        elif cid == b'MAP ':
            guid = r.guid()
            bank.maps[guid] = r.array(lambda x: x.take('ff'))
        elif cid == b'WAV ':
            guid = r.guid()
            raw, _ = r.take('IH')
            subsound, mode = r.take('II')
            bank.waveforms[guid] = Waveform(guid, bank.name, subsound, mode, raw)


def curve_points(curve, timeline_source: bool):
    """A curve's points as (x, y, shape, kind): x a timeline position (samples) or a parameter value."""
    return [(float(p[0]) if timeline_source else p[1], p[2], p[3], p[4]) for p in curve]


def map_value(points, x):
    """A piecewise-linear property map at x, held flat past its ends."""
    if x <= points[0][0]:
        return points[0][1]
    for (x0, y0), (x1, y1) in itertools.pairwise(points):
        if x <= x1:
            return y0 + (y1 - y0) * (x - x0) / (x1 - x0)
    return points[-1][1]


# ---------------------------------------------------------------- the whole project

KINDS = ('events', 'timelines', 'instruments', 'waveforms', 'buses', 'effects', 'vcas', 'parameters', 'layouts',
         'controllers', 'curves', 'maps', 'modulators', 'snapshots', 'props')  # fmt: skip


@dataclass
class Project:
    """The banks merged by GUID (the first copy of a shared object wins; an event lists all its banks)."""

    banks: list
    strings: dict
    by_kind: dict = field(default_factory=dict)

    @classmethod
    def from_folder(cls, folder: Path):
        strings_bank = next(folder.glob('*.strings.bank'))
        banks = [read_bank(p) for p in sorted(folder.glob('*.bank')) if p != strings_bank]
        banks.sort(key=lambda b: b.name != 'Master')  # Master first: shared objects come from it
        project = cls(banks, read_bank(strings_bank).strings)
        for kind in KINDS:
            merged = {}
            for bank in banks:
                for guid, item in getattr(bank, kind).items():
                    if guid in merged and kind == 'events':
                        merged[guid].banks.append(bank.name)
                    merged.setdefault(guid, item)
            project.by_kind[kind] = merged
        return project

    def __getattr__(self, name):
        if name in KINDS:
            return self.by_kind[name]
        raise AttributeError(name)

    def path(self, guid):
        return self.strings.get(guid, '')

    def bank(self, name):
        return next(b for b in self.banks if b.name == name)

    def subsound(self, waveform: Waveform):
        return self.bank(waveform.bank).subsounds[waveform.subsound]

    def event_parameters(self, event: Event):
        return [self.parameters.get(self.layouts[g].parameter) for g in event.layouts if g in self.layouts]

    def output_bus(self, event: Event):
        """The mixer bus an event plays into: its input bus's parent."""
        bus = self.buses.get(event.input_bus)
        return bus.parent if bus else ZERO

    def is_3d(self, event: Event):
        bus = self.buses.get(event.master_bus)
        return bus is not None and any(
            self.effects.get(g) is not None and self.effects[g].dsp in (DSP_PAN, DSP_OBJECTPAN) for g in bus.effects
        )

    def waveforms_of(self, guid, seen=None):
        """The waveforms an instrument can play: its own, its playlist's, a nested event's (recursively)."""
        seen = set() if seen is None else seen
        if guid in seen:
            return []
        seen.add(guid)
        inst = self.instruments.get(guid)
        if inst is None:
            return []
        found = [inst.waveform] if inst.kind == 'single' else []
        for child, _ in inst.playlist:
            found += self.waveforms_of(child, seen)
        if inst.kind == 'event' and inst.event in self.events:
            found += self.event_waveforms(self.events[inst.event], seen)
        return found

    def event_waveforms(self, event: Event, seen=None):
        seen = set() if seen is None else seen
        timeline = self.timelines.get(event.timeline)
        guids = [p.instrument for p in timeline.placements] if timeline else []
        for transition in timeline.transitions if timeline else []:
            if transition.timeline:
                guids += [p.instrument for p in transition.timeline.placements]
        for layout in event.layouts:
            guids += self.layouts[layout].instruments if layout in self.layouts else []
        found = []
        for guid in guids:
            found += self.waveforms_of(guid, seen)
        return found

    def features(self, event: Event):
        """What an event uses beyond what Butcher's runtime plays, and what the reader does not understand
        ('?' first)."""
        found = set()
        timeline = self.timelines.get(event.timeline)
        if timeline is None:
            return {'? no timeline'}
        if timeline.unknown:
            found.add('? third placement list')
        markers = {m.guid: m for m in timeline.markers}
        for t in timeline.transitions:
            if t.condition.parameters() is None:
                found.add('? condition opcode 3')
            if t.destination not in markers:
                found.add('? transition to no marker')
            if t.quantization != (0, 0):
                found.add('quantized transition')
            if t.chance != 100.0:
                found.add('transition chance')
            if t.timeline is not None:
                found.add('transition timeline with instruments' if t.timeline.placements else 'transition fade')
        guids = [p.instrument for p in timeline.placements]
        for layout in event.layouts:
            if self.layouts.get(layout) and self.layouts[layout].instruments:
                found.add('instruments on a parameter sheet')
                guids += self.layouts[layout].instruments
        for guid in guids:
            inst = self.instruments.get(guid)
            if inst is None:
                found.add('? instrument not found')
                continue
            if inst.kind in ('scatterer', 'command'):
                found.add(f'{inst.kind} instrument')
            if inst.kind == 'event':
                target = self.events.get(inst.event)
                found.add('snapshot instrument' if target and target.snapshot != ZERO else 'nested event')
            if inst.trigger.ops and not self.layouts_hold(event, guid):
                found.add('trigger condition')
            if inst.trigger.parameters() is None:
                found.add('? condition opcode 3')
            if inst.start_offset:
                found.add('start offset')
            if inst.delay != (0.0, 0.0):
                found.add('trigger delay')
            if inst.probability != 100.0:
                found.add('trigger probability')
        for prop_owner in [*guids, event.master_bus, *event.tracks]:
            for prop in self.props.get(prop_owner, {}).values():
                for guid in prop.modulators:
                    modulator = self.modulators.get(guid)
                    if modulator and modulator.kind not in (MOD_AHDSR, MOD_RANDOM):
                        found.add(f'? modulator kind {modulator.kind}')
                    elif modulator and modulator.kind == MOD_AHDSR:
                        found.add('AHDSR')
        return found

    def layouts_hold(self, event, guid):
        return any(guid in self.layouts[g].instruments for g in event.layouts if g in self.layouts)


# ---------------------------------------------------------------- the summary


def wav_frames(path: Path):
    """The sample frames in a PCM WAV file (vgmstream's 16-bit output)."""
    data = path.read_bytes()
    fmt, chunk = data.find(b'fmt '), data.find(b'data')
    block = int.from_bytes(data[fmt + 20 : fmt + 22], 'little')
    return int.from_bytes(data[chunk + 4 : chunk + 8], 'little') // block


def summary(project: Project):
    say = print
    events = {g: e for g, e in project.events.items() if e.snapshot == ZERO}
    named = {g: e for g, e in events.items() if project.path(g)}
    say(f'{len(project.banks)} banks (+ strings): ' + ', '.join(b.name for b in project.banks))
    say(f'paths: {Counter(p.split(":")[0] for p in project.strings.values())}')
    say(f'events: {len(events)} ({len(named)} with a path, {len(events) - len(named)} nested), '
        f'{sum(len(e.banks) > 1 for e in events.values())} in more than one bank; '
        f'{sum(project.is_3d(e) for e in named.values())} with a panner on the master bus')  # fmt: skip
    say(f'snapshots: {len(project.snapshots)}: ' + ', '.join(
        sorted(project.path(e.guid) for e in project.events.values() if e.snapshot != ZERO)))  # fmt: skip
    kinds = Counter(i.kind for i in project.instruments.values())
    say(f'instruments: {sum(kinds.values())}: ' + ', '.join(f'{v} {k}' for k, v in kinds.most_common()))
    placed = Counter((project.instruments[p.instrument].kind, 'async' if p.asynchronous else 'sync')
                     for t in project.timelines.values() for p in t.placements)  # fmt: skip
    say('  on timelines: ' + ', '.join(f'{v} {k} {s}' for (k, s), v in sorted(placed.items())))
    say(f'  looping: {sum(i.loop for i in project.instruments.values())}, '
        f'trimmed: {sum(bool(i.trim) for i in project.instruments.values())}, '
        f'with trigger conditions: {sum(bool(i.trigger.ops) for i in project.instruments.values())}')  # fmt: skip
    params = project.parameters
    say(f'parameters: {len(params)} ({sum(p.is_global for p in params.values())} global: '
        + ', '.join(sorted(p.name for p in params.values() if p.is_global)) + '; '
        f'{sum(bool(p.labels) for p in params.values())} labeled, '
        f'{sum(bool(p.flags & PARAM_BUILTIN) for p in params.values())} built-in)')  # fmt: skip
    timelines = [project.timelines[e.timeline] for e in events.values() if e.timeline in project.timelines]
    transitions = [t for tl in timelines for t in tl.transitions]
    say(f'timelines: {sum(len(t.markers) for t in timelines)} markers '
        f'({sum(m.region for t in timelines for m in t.markers)} loop regions), {len(transitions)} transitions '
        f'({sum(bool(t.condition.ops) for t in transitions)} conditional, '
        f'{sum(t.timeline is not None for t in transitions)} with a transition timeline), '
        f'{sum(len(t.tempos) for t in timelines)} tempo markers')  # fmt: skip
    buses = Counter(b.kind for b in project.buses.values())
    say(f'buses: {dict(buses)}; mixer buses with paths: '
        f'{sum(1 for g in project.buses if project.path(g).startswith("bus:/"))}; VCAs: '
        + ', '.join(f'{project.path(v.guid)} ({len(v.buses)} buses)' for v in project.vcas.values()))  # fmt: skip
    effects = Counter(DSP_NAMES.get(e.dsp, e.kind if e.dsp < 0 else f'dsp {e.dsp}') for e in project.effects.values())
    say('effects: ' + ', '.join(f'{v} {k}' for k, v in effects.most_common()))
    say(f'automation: {len(project.controllers)} controllers, properties '
        f'{dict(Counter(c.prop for c in project.controllers.values()).most_common())}')  # fmt: skip
    modulators = Counter((m.kind, m.prop) for m in project.modulators.values())
    say(f'modulators (kind, property): {dict(modulators.most_common())}')
    for guid, snapshot in project.snapshots.items():
        event = next(e for e in project.events.values() if e.snapshot == guid)
        changes = ', '.join(
            f'{project.path(t) or kind_of(project, t)} {PROP_NAMES.get(p, f"prop {p}")} {v:g}'
            for t, p, v, _ in snapshot.entries
        )
        say(f'  {project.path(event.guid)} (priority {snapshot.priority}): {changes}')
    unknown = sorted({u for b in project.banks for u in b.unknown})
    say(f'lists not read that have objects: {unknown or "none"}')

    # Waveforms: every one an instrument plays resolves to a subsong of its bank.
    waveforms = project.waveforms
    played = {w for e in events.values() for w in project.event_waveforms(e)}
    missing = [w for w in played if w not in waveforms]
    bad = [
        w for w in played if w in waveforms and waveforms[w].subsound >= len(project.bank(waveforms[w].bank).subsounds)
    ]
    subsongs = sum(len(b.subsounds) for b in project.banks)
    say(f'waveforms: {len(waveforms)} in WAV chunks, {subsongs} FSB5 subsongs, {len(played)} played by events; '
        f'{len(missing)} not found, {len(bad)} past their FSB5; '
        f'loading modes {dict(Counter(w.mode for w in waveforms.values()))}')  # fmt: skip
    streamed = [project.subsound(w) for w in waveforms.values() if w.stream]
    if streamed:
        say(f'  streamed: {len(streamed)}, {min(s.samples / s.rate for s in streamed):.1f} to '
            f'{max(s.samples / s.rate for s in streamed):.1f} s')  # fmt: skip

    features = {g: project.features(e) for g, e in named.items()}
    counts = Counter(f for fs in features.values() for f in fs)
    say('event features (events with a path):')
    for feature, count in sorted(counts.items()):
        say(f'  {count:4d} {feature}')
    not_understood = {g: sorted(f for f in fs if f.startswith('?')) for g, fs in features.items()}
    not_understood = {g: fs for g, fs in not_understood.items() if fs}
    say(f'events with features the reader does not understand: {len(not_understood)}')
    for guid, fs in sorted(not_understood.items(), key=lambda kv: project.path(kv[0])):
        say(f'  {project.path(guid)}: {", ".join(fs)}')
    return played


def kind_of(project, guid):
    for kind in ('buses', 'effects', 'vcas', 'instruments'):
        if guid in project.by_kind[kind]:
            item = project.by_kind[kind][guid]
            return f'{kind[:-1]} {getattr(item, "kind", "")} {guid_text(guid)[:8]}'.replace('  ', ' ')
    return guid_text(guid)[:8]


def decode_check(project: Project, folder: Path, played, count: int, out: Path, vgmstream: Path):
    """Decodes `count` played subsongs (spread over the banks, streamed and not) with vgmstream and compares
    their sample frames with the FSB5's."""
    import subprocess

    waveforms = sorted((project.waveforms[g] for g in played if g in project.waveforms),
                       key=lambda w: (w.bank, w.subsound))  # fmt: skip
    picks = []
    by_bank = {}
    for w in waveforms:
        by_bank.setdefault(w.bank, []).append(w)
    for ws in itertools.cycle(list(by_bank.values())):
        if len(picks) >= min(count, len(waveforms)):
            break
        pick = next((w for w in ws if w not in picks and (w.stream or len(picks) % 2)), None) or next(
            (w for w in ws if w not in picks), None
        )
        if pick:
            picks.append(pick)
    out.mkdir(parents=True, exist_ok=True)
    ok = 0
    for w in picks:
        sub = project.subsound(w)
        wav = out / f'{w.bank}_{w.subsound:03d}.wav'
        # -i: play once (no loop points); -s: the subsong, from 1.
        subprocess.run(
            [vgmstream, '-i', '-s', str(w.subsound + 1), '-o', str(wav), str(folder / f'{w.bank}.bank')],
            check=True,
            capture_output=True,
        )
        frames = wav_frames(wav)
        ok += frames == sub.samples
        print(f'  {w.bank} #{w.subsound} {sub.name!r}: {sub.channels} ch {sub.rate} Hz, FSB5 {sub.samples} '
              f'frames, vgmstream {frames}{"" if frames == sub.samples else "  MISMATCH"}'
              f'{"  (streamed)" if w.stream else ""}')  # fmt: skip
    print(f'vgmstream: {ok} of {len(picks)} decoded with the FSB5 sample count, into {out}')


def main():
    import argparse

    sys.path.insert(0, str(Path(__file__).resolve().parent))
    from common import EXTERNAL, WORK, default_game, game_data

    parser = argparse.ArgumentParser(description=__doc__.split('\n\n')[0])
    parser.add_argument('--game', type=Path, default=None)
    parser.add_argument('--decode', type=int, default=8, help='subsongs to decode with vgmstream (0: none)')
    args = parser.parse_args()
    folder = game_data(args.game or default_game()) / 'StreamingAssets'
    project = Project.from_folder(folder)
    played = summary(project)
    if args.decode:
        decode_check(project, folder, played, args.decode, WORK / 'fmod-clips',
                     EXTERNAL / 'vgmstream' / 'vgmstream-cli.exe')  # fmt: skip


if __name__ == '__main__':
    if hasattr(sys.stdout, 'reconfigure'):
        sys.stdout.reconfigure(encoding='utf-8')
    main()
