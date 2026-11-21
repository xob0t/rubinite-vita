"""The PS Vita build from a snapshot of one commit, in a short folder of its own, so edits anywhere during the build
can't reach it (infra3; docs/build.md, "Snapshot builds").

    uv run tools/console/snapshot_build.py --commit vita-port                     # code, link, project, build, package
    uv run tools/console/snapshot_build.py --commit <rev> --stages build,package
    uv run tools/console/snapshot_build.py --commit <rev> --code-only             # code, link, code module, package
    uv run tools/console/snapshot_build.py --commit <rev> --code-only --check-only   # only say whether it may
    uv run tools/console/snapshot_build.py --compare <build folder> <build folder>  # file lists, hashes, the module

The commit is checked out (git worktree add --detach, then git checkout --detach) into C:\\rubinite-vita-build\\<slot>,
with junctions to the main checkout's work/, builds/, artifacts/ and tools/external (as tools/worktree.py makes), and
marked as a build snapshot (stages.py), which pipeline.py runs in. The folder's name has "rubinite-vita" in it, so
work/bin/throttle.ps1 takes its processes too. Each stage's output goes to work/snapshot/<time>-<commit>/<stage>.out,
with the times in times.json. The script holds vita-build for the whole run (it takes it itself, or runs inside
`lock.py run vita-build`) and posts a line to work/HANDOFF.md's Log when it starts, ends or fails (--no-log: not).

--out <folder>: build there instead of builds/rub-<version>-vita, the VPK beside it. For --code-only, a folder that
doesn't exist yet starts as a copy of --base (default builds/rub-<version>-vita): hard links, but real copies of the
files a code-only build writes, so the base's files never change.

--code-only refuses unless every file that differs between the data's commit (the build folder's stages.RECORD, or
--data-commit for a folder from before the records) and the commit is code or neutral (stages.classify); then
make.py --code-only refuses on new assemblies, other serialized types or other project and build switches.
--assume-code <path>: count that file as code (the line says so, and the record keeps it).
"""

import argparse
import hashlib
import json
import os
import shutil
import subprocess
import sys
import time
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / 'tools' / 'downgrade'))
import common  # noqa: E402
import lock  # noqa: E402
import stages  # noqa: E402

SLOTS = Path(r'C:\rubinite-vita-build')  # "rubinite-vita": the throttle's match (work/bin/throttle.ps1)
SHARED = ('work', 'builds', 'artifacts', 'tools/external')  # tools/worktree.py's
STAGES = ('code', 'link', 'project', 'build', 'package')
DEFAULT_OUT = common.build_folder('vita', version=common.TARGET)
HANDOFF = common.WORK / 'HANDOFF.md'


def main_checkout():
    out = stages.git('rev-parse', '--path-format=absolute', '--git-common-dir').strip()
    return Path(out).resolve().parent


def say(text):
    print(f'{time.strftime("%H:%M:%S")} {text}', flush=True)


def post(args, text):
    """A line in the HANDOFF Log."""
    if args.no_log:
        return
    with HANDOFF.open('a', encoding='utf-8', newline='\n') as f:
        f.write(f'- {time.strftime("%H:%M")} {args.who} (snapshot_build): {text}\n')


# --------------------------------------------------------------------------- the snapshot


def prepare(slot, commit):
    """The slot at the commit, clean, with the junctions and the marker."""
    if len(str(slot)) > common.MAX_ROOT:
        sys.exit(f'{slot} is longer than {common.MAX_ROOT} characters (common.MAX_ROOT)')
    if not (slot / '.git').exists():
        SLOTS.mkdir(parents=True, exist_ok=True)
        stages.git('worktree', 'add', '--detach', str(slot), commit)
    else:
        if changed := stages.dirty(slot):
            sys.exit(f'{slot} has local changes ({", ".join(changed[:5])}): a snapshot is never edited; look, then '
                     f'git -C {slot} checkout -- . or remove the slot')  # fmt: skip
        stages.git('checkout', '--quiet', '--detach', commit, cwd=slot)
    main = main_checkout()
    import _winapi

    for name in SHARED:
        link, target = slot / name, main / name
        if os.path.isjunction(link):
            if os.path.samefile(link, target):
                continue
            os.rmdir(link)  # the junction only
        elif link.exists():
            sys.exit(f'{link} is a real folder, not a junction to {target}: move it away')
        link.parent.mkdir(parents=True, exist_ok=True)
        _winapi.CreateJunction(str(target), str(link))
    head = stages.git('rev-parse', 'HEAD', cwd=slot).strip()
    if head != commit:
        sys.exit(f'{slot} is at {head}, not {commit}')
    stages.write_marker(slot, commit)


def environment(slot):
    env = {k: v for k, v in os.environ.items() if k not in ('VIRTUAL_ENV', 'RUB_WORKTREE_PIPELINE', 'PYTHONPATH')}
    env[stages.SNAPSHOT_ENV] = str(slot)
    env['PYTHONUTF8'] = '1'
    return env


def run_stage(name, command, slot, logs, times):
    """One stage in the slot, its output to logs/<name>.out; stops with the log's end on a failure."""
    log = logs / f'{name}.out'
    say(f'{name}: {" ".join(command)}')
    start = time.time()
    with log.open('w', encoding='utf-8', errors='replace') as f:
        code = subprocess.run(
            ['uv', 'run', *command], cwd=slot, env=environment(slot), stdout=f, stderr=subprocess.STDOUT, check=False
        ).returncode
    times[name] = round(time.time() - start)
    (logs / 'times.json').write_text(json.dumps(times, indent=1), encoding='utf-8')
    tail = log.read_text(encoding='utf-8', errors='replace').splitlines()[-12:]
    if code:
        print('\n'.join(tail))
        raise StageFailed(name, code, log)
    say(f'{name}: done in {times[name]} s; {tail[-1] if tail else ""}')


class StageFailed(Exception):
    def __init__(self, stage, code, log):
        super().__init__(f'{stage} failed (exit code {code}), see {log}')
        self.stage = stage


# --------------------------------------------------------------------------- code-only


def code_only_check(args, commit, folder):
    """(data commit, [assumed paths]) or a stop with the data-stage files that changed."""
    record = stages.read_record(folder)
    data = record.get('data')
    data_commit = args.data_commit or (data or {}).get('commit')
    if not data_commit:
        sys.exit(f'{folder} has no {stages.RECORD} (built before the records): name its data commit with '
                 '--data-commit <sha>, from the Log line that announced it')  # fmt: skip
    if data and data.get('dirty') and not args.data_commit:
        sys.exit(f"{folder}'s data was built from a checkout with local edits ({', '.join(data['dirty'][:5])}): "
                 'no commit to compare with; build it in full')  # fmt: skip
    data_commit = stages.git('rev-parse', '--verify', f'{data_commit}^{{commit}}').strip()
    changes = stages.classify(data_commit, commit)
    assumed = sorted(set(args.assume_code or []))
    blocking = [(p, d) for p, kind, d in changes if kind == stages.DATA and p not in assumed]
    print(f'Since the data commit {data_commit[:12]}: {len(changes)} files differ')
    for path, kind, detail in changes:
        mark = ' (assumed code: --assume-code)' if kind == stages.DATA and path in assumed else ''
        print(f'  {kind:<8} {path}{f"  [{detail}]" if detail else ""}{mark}')
    if blocking:
        sys.exit('Code-only build refused: these feed the data, so a full build is needed:\n  '
                 + '\n  '.join(f'{p}{f" ({d})" if d else ""}' for p, d in blocking))  # fmt: skip
    return data_commit, [p for p in assumed if any(p == c[0] for c in changes)]


# The files a code-only build writes into the build folder: real copies in a --out copy of --base.
def written_by_code_only(relative):
    sys.path.insert(0, str(ROOT / 'tools' / 'builder'))
    import il2cpp

    return (
        relative in il2cpp.OUTPUTS
        or (relative.startswith('Media/Resources/') and relative.endswith('-resources.dat'))
        or relative.startswith('Media/Plugins/')
        or relative in ('Media/boot.config', stages.INFO, stages.RECORD)
    )


def copy_base(base, out):
    """out as a copy of base: hard links, but real copies of what a code-only build writes."""
    if not any((base / 'Media').glob('level*')):
        sys.exit(f'{base} has no data build to start from')
    linked = copied = 0
    for path in sorted(base.rglob('*')):
        relative = path.relative_to(base)
        target = out / relative
        if path.is_dir():
            target.mkdir(parents=True, exist_ok=True)
            continue
        target.parent.mkdir(parents=True, exist_ok=True)
        if written_by_code_only(relative.as_posix()):
            shutil.copy2(path, target)
            copied += 1
        else:
            os.link(path, target)
            linked += 1
    say(f'{out}: {linked} files hard-linked from {base}, {copied} copied')


def shares_files(folder):
    """A file of the folder that is also another folder's (a hard link): a data build would write through it."""
    return next((p for p in folder.rglob('*') if p.is_file() and p.stat().st_nlink > 1), None)


# --------------------------------------------------------------------------- comparing two builds


def sha256(path):
    h = hashlib.sha256()
    with path.open('rb') as f:
        while chunk := f.read(1 << 22):
            h.update(chunk)
    return h.hexdigest()


def compare(a, b):
    """Every file of two build folders: the same bytes, different, or only in one; the code module by its facts."""
    sys.path.insert(0, str(ROOT / 'tools' / 'builder'))
    files = [{p.relative_to(f).as_posix(): p for p in f.rglob('*') if p.is_file()} for f in (a, b)]
    same, differ = [], []
    for name in sorted(files[0].keys() & files[1].keys()):
        x, y = files[0][name], files[1][name]
        if x.stat().st_size == y.stat().st_size and (os.path.samefile(x, y) or sha256(x) == sha256(y)):
            same.append(name)
        else:
            differ.append(name)
    only = [sorted(files[0].keys() - files[1].keys()), sorted(files[1].keys() - files[0].keys())]
    print(f'{a} vs {b}: {len(same)} files the same, {len(differ)} differ, {len(only[0])} only in the first, '
          f'{len(only[1])} only in the second')  # fmt: skip
    for name in differ:
        x, y = files[0][name], files[1][name]
        print(f'  differs: {name} ({x.stat().st_size:,} vs {y.stat().st_size:,} bytes)')
    for side, names in zip(('first', 'second'), only, strict=True):
        for name in names:
            print(f'  only in the {side}: {name}')
    module = 'Media/Modules/il2CppAssemblies.suprx'
    if module in differ:
        import il2cpp

        print(f'{module}: not reproducible (il2cpp.py: the link order); its facts:')
        for line in il2cpp.compare(a, b)[-8:]:
            print('  ' + line)
    return 0


# --------------------------------------------------------------------------- main


def build(args):
    commit = stages.git('rev-parse', '--verify', f'{args.commit}^{{commit}}').strip()
    if subprocess.run(['git', '-C', str(ROOT), 'cat-file', '-e', f'{commit}:tools/downgrade/stages.py'],
                      capture_output=True, check=False).returncode:  # fmt: skip
        sys.exit(f"{commit[:12]} predates build snapshots (no tools/downgrade/stages.py): its pipeline.py won't run "
                 'in a snapshot')  # fmt: skip
    out = args.out.resolve() if args.out else DEFAULT_OUT
    stage_list = ['code', 'link', 'code-module', 'package'] if args.code_only else args.stages.split(',')
    if unknown := [s for s in stage_list if s not in (*STAGES, 'code-module')]:
        sys.exit(f'unknown stages {unknown}; they are {", ".join(STAGES)}')
    data_commit, assumed = (None, [])
    if args.code_only:
        base = out if (out / 'Media').exists() else args.base.resolve()
        data_commit, assumed = code_only_check(args, commit, base)
        if args.check_only:
            print(f'A code-only build of {commit[:12]} over {base} may go ahead.')
            return 0
    elif args.check_only:
        sys.exit('--check-only goes with --code-only')
    if 'vita-build' not in lock.held_here():
        holder = f'{args.who}: snapshot build {commit[:12]}{" code-only" if args.code_only else ""}'
        command = [sys.executable, str(Path(__file__).resolve()), *sys.argv[1:]]
        lock_py = ROOT / 'tools' / 'downgrade' / 'lock.py'
        say(f'waiting for vita-build (up to {args.wait} s) as "{holder}"')
        return subprocess.run(
            [sys.executable, str(lock_py), 'run', 'vita-build', holder, '--wait', str(args.wait), '--', *command],
            check=False,
        ).returncode
    if not (common.WORK / 'bin' / 'throttle.pid').exists():
        say('WARNING: work/bin/throttle.ps1 is not running (the user games on this PC; it stays on)')
    slot = SLOTS / args.slot
    stamp = time.strftime('%m%d-%H%M')
    logs = common.WORK / 'snapshot' / f'{stamp}-{commit[:12]}'
    logs.mkdir(parents=True, exist_ok=True)
    kind = 'code-only' if args.code_only else '+'.join(stage_list)
    post(args, f'SNAPSHOT BUILD started: {kind} of {commit[:12]} in {slot} -> {out} (logs {logs.relative_to(ROOT)})')
    start = time.time()
    times = {}
    try:
        prepare(slot, commit)
        if args.code_only and not (out / 'Media').exists():
            copy_base(args.base.resolve(), out)
        elif not args.code_only and out != DEFAULT_OUT and out.exists() and (shared := shares_files(out)):
            sys.exit(f'{shared} is hard-linked with another build: a data build would write through it; use a new '
                     '--out folder')  # fmt: skip
        out_args = ['--out', str(out)] if out != DEFAULT_OUT else []
        for stage in stage_list:
            if stage == 'code-module':
                command = ['tools/builder/make.py', '--code-only', '--out', str(out)]
                if args.data_commit:
                    command += ['--data-commit', data_commit]
            else:
                command = ['tools/downgrade/pipeline.py', stage, *(out_args if stage in ('build', 'package') else [])]
            run_stage(stage, command, slot, logs, times)
    except (StageFailed, SystemExit, Exception) as e:
        times['total'] = round(time.time() - start)
        (logs / 'times.json').write_text(json.dumps(times, indent=1), encoding='utf-8')
        post(args, f'SNAPSHOT BUILD FAILED {getattr(e, "stage", "setup")}: {kind} of {commit[:12]}: {e}')
        if isinstance(e, StageFailed):
            sys.exit(f'SNAPSHOT BUILD FAILED: {e}')
        raise
    times['total'] = round(time.time() - start)
    (logs / 'times.json').write_text(json.dumps(times, indent=1), encoding='utf-8')
    if assumed:
        record = stages.read_record(out)
        record.setdefault('code', {})['assumed_code'] = assumed
        stages.write_record(out, record)
    vpk = out.with_name(out.name + '.vpk')
    digest = sha256(vpk) if 'package' in stage_list and vpk.exists() else None
    info = out / stages.INFO
    info = '; '.join(info.read_text(encoding='ascii').splitlines()) if info.exists() else ''
    steps = ', '.join(f'{k} {v} s' for k, v in times.items())
    say(f'done: {steps}')
    if digest:
        say(f'{vpk} ({vpk.stat().st_size / 2**20:.0f} MB) sha256 {digest}')
    post(args, f'SNAPSHOT BUILD done: {kind} of {commit[:12]} -> {out} ({steps})'
         + (f'; VPK {vpk.name} sha256 {digest}' if digest else '') + (f'; {info}' if info else '')
         + (f'; assumed code: {", ".join(assumed)}' if assumed else ''))  # fmt: skip
    return 0


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument('--commit', help='the commit to build (a hash, a branch: resolved once, at the start)')
    parser.add_argument('--stages', default=','.join(STAGES), help=f'comma-separated, of {", ".join(STAGES)}')
    parser.add_argument('--code-only', action='store_true', help='code, link, the code module and package')
    parser.add_argument('--check-only', action='store_true', help='--code-only: only check that it may')
    parser.add_argument('--data-commit', help="--code-only: the data's commit, for a folder from before the records")
    parser.add_argument('--assume-code', action='append', metavar='PATH', help='--code-only: count PATH as code')
    parser.add_argument('--out', type=Path, help=f'the build folder (default {DEFAULT_OUT})')
    parser.add_argument('--base', type=Path, default=DEFAULT_OUT, help='--code-only into a new --out: copied from')
    parser.add_argument('--slot', default='snap', help=rf'the snapshot folder: {SLOTS}\<slot>')
    parser.add_argument('--who', default='build owner', help="the lock holder's and the Log line's name")
    parser.add_argument('--wait', type=int, default=3600, help='seconds to wait for vita-build')
    parser.add_argument('--no-log', action='store_true', help='post nothing to the HANDOFF Log')
    parser.add_argument('--compare', nargs=2, type=Path, metavar='FOLDER', help='compare two build folders')
    args = parser.parse_args()
    if args.compare:
        return compare(*args.compare)
    if not args.commit:
        parser.error('--commit is needed (or --compare)')
    return build(args)


if __name__ == '__main__':
    sys.exit(main())
