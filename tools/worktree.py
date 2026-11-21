"""Point a linked git worktree's untracked folders at the main checkout's, so every tree shares one set of
locks, caches, players, logs and builds (docs/worktrees.md).

    git worktree add -b <agent> ../rubinite-vita-<agent> vita-port
    cd ../rubinite-vita-<agent> && uv run tools/worktree.py setup
    uv run tools/worktree.py check       # what setup made, and that the locks are the main checkout's
    uv run tools/worktree.py remove      # the junctions only; then git worktree remove <path>

setup makes a directory junction (no admin rights needed) for each folder in SHARED, to the folder of the
same name in the main checkout (git's common directory's parent). lock.py and common.py find work/ as
<their checkout>/work, so through the junction they open the main checkout's lock files. Nothing in the
main checkout changes.

Run remove before `git worktree remove`: git (2.56 for Windows) deletes the tree's files without
following a junction, but leaves the junction and the tree's folder behind. remove only unlinks
junctions (os.rmdir on a junction never touches its target).
"""

import argparse
import os
import subprocess
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
# Not in git (.gitignore). artifacts/ holds vita.py's record of what is on the console and the crash symbols.
SHARED = ('work', 'builds', 'artifacts', 'tools/external')


def main_checkout():
    """The main checkout: the folder holding git's common directory (.git)."""
    common = subprocess.run(
        ['git', '-C', str(ROOT), 'rev-parse', '--path-format=absolute', '--git-common-dir'],
        check=True, capture_output=True, text=True,
    ).stdout.strip()
    return Path(common).resolve().parent


def linked():
    """Whether this checkout is a linked worktree (its .git is a file naming the common directory)."""
    return (ROOT / '.git').is_file()


def setup(main):
    for name in SHARED:
        link, target = ROOT / name, main / name
        if not target.is_dir():
            sys.exit(f'{target} is missing in the main checkout')
        if os.path.isjunction(link):
            if Path(os.path.realpath(link)) == Path(os.path.realpath(target)):
                print(f'{name}: already a junction to {target}')
                continue
            sys.exit(f'{name} is a junction to {os.path.realpath(link)}, not {target}: run remove first')
        if link.exists():
            if link.is_dir() and not any(link.iterdir()):
                link.rmdir()  # an empty folder something made before setup
            else:
                sys.exit(f'{link} exists and is not empty: move it away (it would hide the shared {name})')
        link.parent.mkdir(parents=True, exist_ok=True)
        import _winapi

        _winapi.CreateJunction(str(target), str(link))
        print(f'{name} -> {target}')
    return check(main)


def check(main):
    problems = []
    for name in SHARED:
        link, target = ROOT / name, main / name
        if not os.path.isjunction(link):
            problems.append(f'{name}: not a junction')
        elif not os.path.samefile(link, target):
            problems.append(f'{name}: a junction to {os.path.realpath(link)}, not {target}')
    sys.path.insert(0, str(ROOT / 'tools' / 'downgrade'))
    import common
    import lock

    for name in ('vita-build', 'pc-build'):
        ours, theirs = lock.path(name), main / 'work' / f'{name}.lock'
        if Path(os.path.realpath(ours)) != Path(os.path.realpath(theirs)):
            problems.append(f'lock {name}: {ours} resolves to {os.path.realpath(ours)}, not {theirs}')
    if Path(os.path.realpath(common.WORK)) != Path(os.path.realpath(main / 'work')):
        problems.append(f'common.WORK {common.WORK} is not the main checkout\'s work/')
    if common.ROOT != ROOT:
        problems.append(f'common.ROOT {common.ROOT} is not this checkout ({ROOT})')
    print(f'this checkout: {ROOT}{" (linked worktree)" if linked() else " (MAIN checkout)"}')
    print(f'main checkout: {main}')
    print(f'locks: {lock.WORK} -> {os.path.realpath(lock.WORK)}; device lock {lock.SHARED_DEVICE_LOCK}')
    print(f'tools/ (compiled from here): {common.HERE.parent}')
    for line in problems:
        print('PROBLEM', line)
    print('ok' if not problems else f'{len(problems)} problem(s)')
    return 1 if problems else 0


def remove():
    for name in SHARED:
        link = ROOT / name
        if os.path.isjunction(link):
            os.rmdir(link)  # the junction only
            print(f'{name}: junction removed')
        elif link.exists():
            print(f'{name}: not a junction, left as it is')
    print(f'now: git worktree remove {ROOT}')
    return 0


def run(argv):
    parser = argparse.ArgumentParser(prog='worktree.py', description=__doc__,
                                     formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument('action', choices=['setup', 'check', 'remove'])
    args = parser.parse_args(argv)
    main = main_checkout()
    if main == ROOT or not linked():
        sys.exit(f'{ROOT} is the main checkout: worktree.py is for a linked worktree (git worktree add)')
    if args.action == 'setup':
        return setup(main)
    if args.action == 'check':
        return check(main)
    return remove()


if __name__ == '__main__':
    sys.exit(run(sys.argv[1:]))
