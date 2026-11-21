"""Build the PS Vita player from the translated project without Unity, in one go.

    uv run tools/builder/make.py [--out dir] [--vpk] [--serial]
    uv run tools/builder/make.py --code-only [--assemblies dir --compat RubCompat.dll] [--out dir] [--vpk]

Lays out the build folder (package.py), writes the serialized data and streams (build.py), builds
the game code module (il2cpp.py), does what the pipeline does to the editor's build (sorts
globalgamemanagers' lists and sets its build GUID, adds the native plugin RubClock and boot.config's
graphics jobs), and with --vpk packages it like the pipeline's `package` stage.

The code module is built on a thread beside the data files (infra3): il2cpp reads the project's
plugins and Unity's files, and the data pass reads the project, so neither waits for the other. The
one thing the module takes from the data is g_PSP2FileCount, the number of data files, which goes
into its ApplicationInfo.o. The thread uses the number the folder's last build wrote (its record,
stages.RECORD), or the files the folder has, or builds/'s; when the data pass ends with another
number, the module is built again with it (il2cpp's object cache makes that the conversion and the
link). --serial: the data first, then the module, as before.

The build folder gets stages.INFO (in the VPK: the commits of its data and its code) and
stages.RECORD (left out of the VPK: what --code-only checks against).

--code-only: the code module of new assemblies (the code stage's, --assemblies, and --compat)
over the folder's data, then the native plugins and boot.config: tools/console/snapshot_build.py
--code-only, which first checks that no data-stage source changed. Stops when the assemblies
serialize differently from those the data was written with, or the project's or the builder's
switches changed, or there is a new assembly.
"""

import argparse
import datetime
import hashlib
import sys
import threading
import time
from pathlib import Path

import il2cpp
import package
import paths
import stages
from paths import progress

import build as data


def make(out, serial=False):
    # Before the data's 20 minutes: from a deeper folder IL2CPP can't read Unity's files (common.MAX_ROOT).
    if problem := paths.common.root_too_long():
        progress.fail(f'make.py: {problem}')
    start = time.time()
    record = stages.read_record(out)
    with progress.display():
        with progress.step('Preparing the build folder'):
            paths.builtin_shaders()
            package.vita_folder(out)
        code = CodeModule(out, predicted_data_files(out, record))
        if not serial:
            code.start()
        try:
            with progress.step('Reading the project'):  # its asset index: about 3 minutes the first time
                build = data.Build(out, platform='vita')
            data.write_all(build)
        except BaseException:
            if code.thread:
                progress.console.print('The data pass failed: waiting for the code module to stop')
                code.join()
            raise
        written = time.time()
        remove_stale(out, build)
        files = il2cpp.data_file_count(out)
        if serial:
            code.data_files = files
            code.run()
        else:
            code.join()
            if code.data_files != files:
                progress.console.print(
                    f'Code module: built for {code.data_files} data files, the data pass wrote {files}: again'
                )
                code.data_files = files
                code.run()
        times = code.times
        pipeline = downgrade_pipeline()
        with progress.step('Making the player data reproducible'):
            pipeline.reproducible_player_data(out / 'Media')
        pipeline.native_plugins(out)
        pipeline.boot_config(out)
        with progress.step('Recording the build'):
            record = {
                'data': {**data_part(pipeline, files), 'seconds': round(written - start)},
                'code': {**code_part(pipeline, out, times), 'seconds': round(code.seconds), 'runs': code.runs},
            }
            stages.write_record(out, record)
    if times['reused']:
        progress.console.print('Code module: reused, its inputs have not changed')
    else:
        steps = ', '.join(f'{k} {times[k]:.0f} s' for k in ('unitylinker', 'il2cpp', 'compile', 'link') if k in times)
        progress.console.print(f'Code module: {steps}')
    overlap = '' if serial else f', the code module beside it ({code.seconds:.0f} s)'
    progress.console.print(f'Data pass {written - start:.0f} s{overlap}; built from {stages.label(record["code"])}')
    progress.done(f'Built {out} in {time.time() - start:.0f} s')


class CodeModule:
    """il2cpp.build on a thread (or not), for a given number of data files."""

    def __init__(self, out, data_files, swap=None):
        self.out, self.data_files, self.swap = out, data_files, swap
        self.thread, self.error, self.times, self.seconds, self.runs = None, None, None, 0, 0

    def run(self):
        start = time.time()
        with progress.step('Code module'):
            self.times = il2cpp.build(self.out, data_files=self.data_files, swap=self.swap)
        self.seconds += time.time() - start
        self.runs += 1

    def start(self):
        def body():
            try:
                self.run()
            except BaseException as e:  # raised again by join, on the main thread
                self.error = e

        self.thread = threading.Thread(target=body, name='code module', daemon=True)
        self.thread.start()

    def join(self):
        self.thread.join()
        self.thread = None
        if self.error:
            raise self.error


def remove_stale(out, build):
    """Remove the data files of an older build that this one didn't write (streams of files that have none now, old
    bundles), so a reused folder ends like a new one: they would ship in the VPK and count in g_PSP2FileCount."""
    media = out / 'Media'
    kept = {'boot.config', 'Resources/unity default resources'}  # package.vita_folder's
    for path in sorted(p for p in media.rglob('*') if p.is_file()):
        name = path.relative_to(media).as_posix()
        if il2cpp.is_code_output('Media/' + name) or name.startswith('Plugins/') or name in kept:
            continue
        if name not in build.written:
            progress.console.print(f'Removing {name}: an older build wrote it, this one did not')
            path.unlink()


def predicted_data_files(out, record):
    """The number of data files the data pass will leave in `out`, before it runs: what the folder's last build
    recorded, or the files it has, or else builds/'s (counted as `out` would have them: native plugins in Media/
    Plugins only when `out` has them yet)."""
    if 'data_files' in record.get('data', {}):
        return record['data']['data_files']
    if any((out / 'Media').glob('level*')):
        return il2cpp.data_file_count(out)

    def plugins(folder):
        return sum(1 for p in (folder / 'Media' / 'Plugins').glob('*') if p.is_file())

    if out != paths.OUT and any((paths.OUT / 'Media').glob('level*')):
        return il2cpp.data_file_count(paths.OUT) - plugins(paths.OUT) + plugins(out)
    return il2cpp.data_file_count(out)


def layout_dlls(names, project=paths.PROJECT, swap=None):
    """The DLLs a layout is read from: the project's plugins of these names, or swap's."""
    found = {p.name: p for p in il2cpp.project_plugins(project) if p.name in names}
    return sorted({**found, **{n: p for n, p in (swap or {}).items() if n in names}}.values())


def layout(pipeline, dlls):
    """(sha256, lines) of the serialized layout (pipeline.serialized_layout); the lines kept under
    work/builder/layouts/<sha256>.txt for a later diff."""
    lines = pipeline.serialized_layout([str(p) for p in dlls], paths.TARGET)
    text = '\n'.join(lines) + '\n'
    sha = hashlib.sha256(text.encode('utf-8')).hexdigest()
    saved = paths.WORK / 'layouts' / f'{sha}.txt'
    saved.parent.mkdir(parents=True, exist_ok=True)
    saved.write_text(text, encoding='utf-8')
    return sha, lines


def rewritten_names(pipeline):
    """The assemblies the code stage writes (the game's, rewritten, and the stand-ins), and RubCompat."""
    folder = pipeline.rewritten_folder(paths.TARGET, 'vita')
    return sorted({p.name for p in folder.glob('*.dll')} | {'RubCompat.dll'})


def data_part(pipeline, files):
    names = rewritten_names(pipeline)
    sha, _ = layout(pipeline, layout_dlls(names))
    return {
        **stages.source(),
        'assemblies': names,
        'layout': sha,
        'switches': pipeline.build_switches('vita', ('project', 'build')),
        'data_files': files,
        'time': datetime.datetime.now().astimezone().isoformat(timespec='seconds'),
    }


def code_part(pipeline, out, times):
    module = out / 'Media' / 'Modules' / 'il2CppAssemblies.suprx'
    return {
        **stages.source(),
        'switches': pipeline.build_switches('vita', ('code', 'player')),
        'module': hashlib.sha256(module.read_bytes()).hexdigest(),
        'times': {k: round(v) if isinstance(v, float) else v for k, v in times.items()},
        'time': datetime.datetime.now().astimezone().isoformat(timespec='seconds'),
    }


def code_only(out, assemblies, compat, data_commit=None):
    """The --code-only build (the module docstring). data_commit: for a folder built before the records, the commit
    its data came from (snapshot_build.py checked the sources since); its layout is then read from the project's
    plugins, which the data was written with unless a project stage ran since."""
    if problem := paths.common.root_too_long():
        progress.fail(f'make.py: {problem}')
    start = time.time()
    pipeline = downgrade_pipeline()
    record = stages.read_record(out)
    before = record.get('data')
    if not before and not data_commit:
        progress.fail(f'{out} has no {stages.RECORD}: build it in full once, or name its data commit (--data-commit)')
    swap = {p.name: p for p in Path(assemblies).glob('*.dll')}
    swap['RubCompat.dll'] = Path(compat)
    names = sorted(swap)
    project_names = {p.name for p in il2cpp.project_plugins(paths.PROJECT)}
    problems = []
    if new := sorted(set(names) - project_names):
        problems.append(f'assemblies the project lacks (the project and the data need them): {", ".join(new)}')
    known = before.get('assemblies') if before else None
    if known and (gone := sorted(set(known) - set(names))):
        problems.append(f'assemblies gone since the data build: {", ".join(gone)}')
    with progress.display():
        with progress.step('Reading the serialized layout'):
            now, now_lines = layout(pipeline, sorted(swap.values()))
            if before and before.get('layout'):
                then = before['layout']
                saved = paths.WORK / 'layouts' / f'{then}.txt'
                then_lines = saved.read_text(encoding='utf-8').splitlines() if saved.exists() else []
            else:
                progress.console.print(
                    'No recorded layout: comparing with the project plugins, which the data was written with '
                    f'(data {data_commit})'
                )
                then, then_lines = layout(pipeline, layout_dlls(names))
        if now != then:
            removed, added = sorted(set(then_lines) - set(now_lines)), sorted(set(now_lines) - set(then_lines))
            for line in [*(f'  - {x}' for x in removed), *(f'  + {x}' for x in added)][:30]:
                progress.console.print(line)
            problems.append(
                f'the serialized types or startup methods changed ({len(removed)} lines gone, {len(added)} new): '
                'the data was written with the old ones'
            )
        switches = pipeline.build_switches('vita', ('project', 'build'))
        if before and (changed := pipeline.changed_inputs(
            {pipeline.SWITCH + k: v for k, v in before.get('switches', {}).items()},
            {pipeline.SWITCH + k: v for k, v in switches.items()},
        )):  # fmt: skip
            problems.append(f'project or build switches changed: {", ".join(changed)}')
        if problems:
            progress.fail('Code-only build refused, a full build is needed:\n  ' + '\n  '.join(problems))
        files = before['data_files'] if before and 'data_files' in before else il2cpp.data_file_count(out)
        code = CodeModule(out, files, swap)
        code.run()
        pipeline.native_plugins(out)
        pipeline.boot_config(out)
        # A folder from before the records: what was checked against stands for its data from now on.
        record['data'] = before or {
            'commit': data_commit, 'dirty': [], 'snapshot': False, 'legacy': True, 'assemblies': names,
            'layout': then, 'switches': switches, 'data_files': files,
        }  # fmt: skip
        record['code'] = {**code_part(pipeline, out, code.times), 'code_only': True}
        stages.write_record(out, record)
    steps = ', '.join(f'{k} {v:.0f} s' for k, v in code.times.items() if isinstance(v, float))
    progress.console.print(f'Code module: {steps}')
    progress.done(
        f'Code-only build of {out} in {time.time() - start:.0f} s: data {stages.label(record["data"])}, '
        f'code {stages.label(record["code"])}'
    )


def downgrade_pipeline():
    sys.path.insert(0, str(paths.ROOT / 'tools' / 'downgrade'))
    import pipeline

    return pipeline


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument('--out', type=Path, default=paths.OUT)
    parser.add_argument('--vpk', action='store_true', help='also package it as a VPK beside the folder')
    parser.add_argument('--serial', action='store_true', help='the code module after the data, not beside it')
    parser.add_argument('--code-only', action='store_true', help="a new code module over the folder's data")
    parser.add_argument('--assemblies', type=Path, help="--code-only: the rewritten assemblies (the code stage's)")
    parser.add_argument('--compat', type=Path, help="--code-only: RubCompat.dll (the code stage's)")
    parser.add_argument('--data-commit', help='--code-only: the data commit of a folder built before the records')
    args = parser.parse_args()
    if args.code_only:
        pipeline = downgrade_pipeline()  # by default the code stage's outputs
        assemblies = args.assemblies or pipeline.rewritten_folder(paths.TARGET, 'vita')
        code_only(args.out, assemblies, args.compat or pipeline.compat_path('vita'), args.data_commit)
    else:
        make(args.out, args.serial)
    if args.vpk:
        downgrade_pipeline().package_vita(args.out)
    return 0


if __name__ == '__main__':
    sys.exit(main())
