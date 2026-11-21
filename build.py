"""Build Rubinite for the PS Vita and/or Windows from your copy of the game: set up, then run the
pipeline's stages in order.

    uv run build.py                      # the VPK: builds/rub-2018.2.19f1-vita.vpk
    uv run build.py --unity              # the VPK built by the Unity editor: builds/rub-2018.2.19f1-vita-unity.vpk
    uv run build.py --windows            # a Windows (Mono) player: builds/rub-2018.2.19f1/Rubinite.exe
    uv run build.py --vita --il2cpp      # the VPK and a Windows IL2CPP player
    uv run build.py --dry-run            # list the stages, run nothing

Runs tools/setup.py for the targets (it installs what is missing and skips what is there), then
tools/downgrade/pipeline.py: rip (skipped while the export matches the game, AssetRipper and its
settings), project, build and, for the PS Vita, package. The PS Vita player is built without the Unity
editor (tools/builder), from Unity's files that setup extracts from its installers: no editor install,
no license. --unity builds it with the editor instead, as the Windows players are. A rerun skips the
rip while the export is current; the builder writes the data again and reuses an unchanged code module.
The stages run under the vita-build or pc-build lock (tools/downgrade/lock.py), waiting for another
job's pipeline to finish first. docs/build.md describes
the requirements, the times and the other options.
"""

import argparse
import contextlib
import os
import subprocess
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent
sys.path.insert(0, str(ROOT / 'tools' / 'downgrade'))
import progress  # noqa: E402
from common import TARGET, WORK, default_game, registry_env, root_too_long  # noqa: E402

PIPELINE = ROOT / 'tools' / 'downgrade' / 'pipeline.py'
LOCK = ROOT / 'tools' / 'downgrade' / 'lock.py'
STAGES = ('rip', 'project', 'build', 'package')
RETRY = 'Fix what it says above and run uv run build.py again: it picks up where it stopped.'
# lock.py run's exit code when the lock stayed held.
LOCK_NOT_TAKEN = 75


def environment():
    """This process's variables, with what setup has just set for the user winning over an older value
    this shell started with."""
    env = dict(os.environ)
    for name in ('SCE_PSP2_SDK_DIR', 'SCE_ROOT_DIR', 'RUB_GAME'):
        value = registry_env(name, 'user')
        if value:
            env[name] = value
    return env


def run(failed, command, env=None):
    """Run a command; stop with failed (what to tell the user) when it fails."""
    code = subprocess.run([str(c) for c in command], env=env or environment(), check=False).returncode
    if code:
        progress.fail(f'\nbuild.py: {failed} (exit code {code}).')


def plan(args):
    """[(stage, pipeline.py arguments, what it makes)] in order, from --from on: the rip, every target's project
    stage (they share the compiled tools in work/bin), the builds, then the PS Vita's package. build runs the
    PS Vita's and the Windows project's builds side by side (parallel_builds)."""
    game = ['--game', args.game] if args.game else []
    steps = []
    if not rip_current(args):
        steps.append(('rip', ['rip', *game], f'work/rip-{TARGET}'))
    if args.vita:
        steps.append(('project', ['project', '--platform', 'vita', *game], f'work/rub-{TARGET}-vita'))
    if args.windows or args.il2cpp:
        steps.append(('project', ['project', '--platform', 'windows', *game], f'work/rub-{TARGET}'))
    editor = ['--unity'] if args.unity else []
    vita = f'builds/rub-{TARGET}-vita' + ('-unity' if args.unity else '')
    if args.vita:
        steps.append(('build', ['build', '--platform', 'vita', *editor, *game], vita))
    if args.windows:
        steps.append(('build', ['build', '--platform', 'windows', *game], f'builds/rub-{TARGET}/Rubinite.exe'))
    if args.il2cpp:
        steps.append(
            (
                'build',
                ['build', '--platform', 'windows', '--backend', 'il2cpp', *game],
                f'builds/rub-{TARGET}-il2cpp/Rubinite.exe',
            )
        )
    if args.vita:
        steps.append(('package', ['package', *editor, *game], f'{vita}.vpk'))
    first = STAGES.index(args.start)
    return [step for step in steps if STAGES.index(step[0]) >= first]


def parallel_builds(steps):
    """The steps in groups to run in turn: the builds of different Unity projects (the PS Vita's, the Windows
    one) together, since each editor imports on one thread; the Windows Mono and IL2CPP builds share a
    project, which one editor at a time may open, so they stay apart. Every other step is a group of its own."""
    groups = []
    for step in steps:
        project = 'vita' if 'vita' in step[1] else 'windows'
        last = groups[-1] if groups else None
        if (
            step[0] == 'build'
            and last
            and last[0][0] == 'build'
            and project not in {('vita' if 'vita' in s[1] else 'windows') for s in last}
        ):
            last.append(step)
        else:
            groups.append([step])
    return groups


def rip_current(args):
    """Whether work/rip-<version> is the export of this game with this AssetRipper and its settings
    (pipeline.rip_is_current); the rip stage itself always exports again."""
    if args.start != 'rip':
        return True
    import pipeline

    if not (WORK / f'rip-{TARGET}' / pipeline.RIP_STAMP).exists():  # no export yet
        return False
    game = Path(args.game) if args.game else default_game()
    return pipeline.rip_is_current(game, WORK / f'rip-{TARGET}', TARGET)


def build(args):
    """The pipeline's stages, in this process, under a build lock."""
    steps = plan(args)
    if not steps:
        progress.done('Nothing to run from that stage for these targets.')
        return
    env = environment()
    for group in parallel_builds(steps):
        if len(group) == 1:
            stage, arguments, output = group[0]
            progress.console.print(f'\nbuild.py: pipeline.py {" ".join(arguments)}  ->  {output}')
            run(f'pipeline.py {stage} failed. {RETRY}', [sys.executable, PIPELINE, *arguments], env)
        else:
            run_together(group, env)
    made = [ROOT / output for _, _, output in steps if output.startswith('builds/')]
    progress.done('\nDone:\n' + '\n'.join(f'  {path}' for path in made))


def run_together(group, env):
    """Builds side by side, each one's output in artifacts/build.py-<platform>.out, shown when all are done."""
    outputs = ROOT / 'artifacts'
    outputs.mkdir(exist_ok=True)
    running = []
    for _, arguments, output in group:
        platform = arguments[arguments.index('--platform') + 1] if '--platform' in arguments else 'build'
        log_path = outputs / f'build.py-{platform}.out'
        progress.console.print(f'\nbuild.py: pipeline.py {" ".join(arguments)}  ->  {output}  (output: {log_path})')
        command = [str(c) for c in [sys.executable, PIPELINE, *arguments]]
        with log_path.open('w', encoding='utf-8') as out:
            process = subprocess.Popen(command, env=env, stdout=out, stderr=subprocess.STDOUT)
        running.append((arguments, log_path, process))
    progress.console.print(f'build.py: {len(running)} builds running side by side')
    # A step for each build while they run, its output's last line as the note
    with progress.display(), contextlib.ExitStack() as steps:
        for arguments, log_path, _ in running:
            name = ' '.join(a for a in arguments if not a.startswith('-'))
            steps.enter_context(progress.following(f'pipeline.py {name}', log_path))
        codes = [process.wait() for _, _, process in running]
    failed = []
    for (arguments, log_path, _), code in zip(running, codes, strict=True):
        lines = log_path.read_text(encoding='utf-8', errors='replace').splitlines()
        progress.console.print(f'\nbuild.py: pipeline.py {" ".join(arguments)} (exit code {code}):')
        progress.console.print('\n'.join(lines[-8:]), markup=False, highlight=False)
        if code:
            failed.append(' '.join(arguments))
    if failed:
        progress.fail(f'\nbuild.py: {"; ".join(failed)} failed. {RETRY}')


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument('--vita', action='store_true', help='the PS Vita VPK (the default without --windows/--il2cpp)')
    parser.add_argument('--windows', action='store_true', help='a Windows player with Mono')
    parser.add_argument('--il2cpp', action='store_true', help='a Windows player with IL2CPP (as the Vita runs code)')
    parser.add_argument('--game', metavar='FOLDER', help="Rubinite, if not in Steam's or GOG's default folder")
    parser.add_argument('--vita-sdk', metavar='PATH', help='your own PS Vita SDK, an archive or a folder')
    parser.add_argument(
        '--unity',
        action='store_true',
        help='build the VPK with the Unity editor instead of the builder: installs the editor, needs a Unity '
        'license (setup patches it with unigate)',
    )
    parser.add_argument('--skip-setup', action='store_true', help='go straight to the pipeline')
    parser.add_argument(
        '--no-unigate', action='store_true', help="keep the editor's license checks (your editor has a license)"
    )
    parser.add_argument(
        '--from',
        dest='start',
        choices=STAGES,
        default='rip',
        help='start at this stage (the earlier ones are done); rip is skipped anyway while the export is current',
    )
    parser.add_argument(
        '--wait',
        type=float,
        default=6 * 3600,
        metavar='SECONDS',
        help="how long to wait for another job's pipeline (the build lock); default 6 hours",
    )
    parser.add_argument('--dry-run', action='store_true', help='list the setup command and the stages, run nothing')
    parser.add_argument('--locked', action='store_true', help=argparse.SUPPRESS)  # build.py under lock.py run
    args = parser.parse_args()
    if not (args.vita or args.windows or args.il2cpp):
        args.vita = True
    # First, before setup's downloads: from a deeper folder the builder's PS Vita build fails at IL2CPP, 20 minutes in.
    # (--unity builds with the installed editor's own files, outside this folder.)
    if args.vita and not args.unity and (problem := root_too_long(extracting=True)):
        progress.fail(f'build.py: {problem}')
    if args.locked or os.environ.get('RUB_LOCK'):
        build(args)
        return

    flags = [f'--{t}' for t, on in (('vita', args.vita), ('il2cpp', args.il2cpp)) if on]
    setup = [sys.executable, ROOT / 'tools' / 'setup.py', *flags, '--then-build']
    setup += ['--game', args.game] if args.game else []
    setup += ['--vita-sdk', args.vita_sdk] if args.vita_sdk else []
    setup += ['--no-unigate'] if args.no_unigate else []
    setup += ['--unity'] if args.unity and args.vita else []
    name = 'vita-build' if args.vita else 'pc-build'
    if args.dry_run:
        if not args.skip_setup:
            print('setup: ' + ' '.join(map(str, ['uv run tools/setup.py', *setup[2:]])))
        print(f'then, under the {name} lock:')
        for stage, arguments, output in plan(args):
            print(f'  {stage:8} uv run tools/downgrade/pipeline.py {" ".join(arguments)}  ->  {output}')
        return
    if not args.skip_setup:
        run(f'setup stopped. {RETRY}', setup)
    # The stages under one build lock, so no other job's pipeline runs between them. lock.py run waits
    # for the lock, ends the editor with build.py if it is stopped, and releases the lock.
    holder = 'build.py: ' + ', '.join(t for t in ('vita', 'windows', 'il2cpp') if getattr(args, t))
    rerun = [sys.executable, ROOT / 'build.py', '--locked', *sys.argv[1:]]
    command = [sys.executable, LOCK, 'run', name, holder, '--wait', str(args.wait), '--', *rerun]
    code = subprocess.run([str(c) for c in command], env=environment(), check=False).returncode
    if code == LOCK_NOT_TAKEN:
        progress.fail(f'\nbuild.py: another job held the {name} lock for {args.wait:.0f} s; try again later.')
    sys.exit(code)


if __name__ == '__main__':
    try:
        main()
    except KeyboardInterrupt:
        progress.fail('\nStopped. Run uv run build.py again to continue.')
