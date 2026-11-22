"""Which build stages each tracked file feeds, the build snapshot's marker, and a build's record of its commits
(infra3; docs/build.md, "Snapshot builds").

A file feeds one of three kinds of output:
- DATA: the project's assets and settings (the project stage's rules) or the builder's data files. A change needs a
  full build.
- CODE: the code module (the rewriter, RubCompat, the stand-ins, IL2CPP's step), the native plugins, boot.config or
  the VPK's packaging. A code-only build (tools/console/snapshot_build.py --code-only) redoes all of these over the
  last full build's data.
- NEUTRAL: shapes no build output (docs, the console helpers, the locks, the checks).
pipeline.py and common.py hold both: their top-level definitions are compared one by one (MIXED_CODE_SIDE), and a
change to one not listed there counts as DATA. Changes to other module-level statements count as DATA too.

The build snapshot: tools/console/snapshot_build.py checks a commit out into a short folder (git worktree add
--detach) and runs the stages there, so edits in the main checkout during the build can't reach it. The tree is a
linked worktree, where pipeline.py stops (docs/worktrees.md) unless snapshot_commit() vouches for it: the marker
snapshot_build.py writes into the tree's git folder names the tree and the commit, RUB_BUILD_SNAPSHOT names the tree,
the tree is at that commit, and no tracked file under it differs from the commit.
"""

import ast
import fnmatch
import json
import os
import subprocess
import sys
import tempfile
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
DATA, CODE, NEUTRAL, MIXED = 'data', 'code', 'neutral', 'mixed'

# (pattern, kind) over the repository-relative path, first match wins; fnmatch's * also matches /.
FILE_STAGES = [
    ('docs/*', NEUTRAL),
    ('README.md', NEUTRAL),
    ('LICENSE', NEUTRAL),
    ('THIRD_PARTY_NOTICES', NEUTRAL),
    ('build.py', NEUTRAL),  # runs the stages
    ('tools/console/*', NEUTRAL),
    ('tools/assess/*', NEUTRAL),
    ('tools/worktree.py', NEUTRAL),
    ('tools/setup.py', NEUTRAL),
    ('tools/downgrade/compat/*', CODE),
    ('tools/downgrade/rewriter/*', CODE),
    ('tools/downgrade/standins/*', CODE),  # compiled by the code stage; their serialized fields: the layout check
    ('tools/downgrade/native/*', CODE),  # Media/Plugins
    ('tools/downgrade/DowngradeAssemblies.cs', CODE),
    ('tools/downgrade/Compat2018.cs', CODE),
    ('tools/downgrade/StubAssembly.cs', CODE),
    ('tools/downgrade/livearea.py', CODE),  # the VPK's LiveArea art
    ('tools/downgrade/SerializedLayout.cs', NEUTRAL),
    ('tools/downgrade/LoadCheck.cs', NEUTRAL),
    ('tools/downgrade/unity/*', DATA),  # copied into the project by editor_scripts
    ('tools/downgrade/vita.py', NEUTRAL),
    ('tools/downgrade/build_symbols.py', NEUTRAL),  # keeps the built module's symbols in work/symbols
    ('tools/downgrade/lock.py', NEUTRAL),
    ('tools/downgrade/lock_test.py', NEUTRAL),
    ('tools/downgrade/winapi.py', NEUTRAL),
    ('tools/downgrade/doctor.py', NEUTRAL),
    ('tools/downgrade/run_player.py', NEUTRAL),
    ('tools/downgrade/mute_players.ps1', NEUTRAL),
    ('tools/downgrade/progress.py', NEUTRAL),
    ('tools/downgrade/stages.py', NEUTRAL),
    ('tools/downgrade/stages_test.py', NEUTRAL),
    ('tools/downgrade/pipeline.py', MIXED),
    ('tools/downgrade/common.py', MIXED),
    ('tools/builder/il2cpp.py', CODE),
    ('tools/builder/il2cpp_locks.py', CODE),
    ('tools/builder/check_*.py', NEUTRAL),
    ('tools/builder/reference.py', NEUTRAL),  # read by the checks only
    ('*', DATA),
]

# The top-level names of the MIXED files that only the code, link, package and quickcode stages, the editor's build,
# the locks or the guards read. Changed imports and other module-level statements count as data.
MIXED_CODE_SIDE = {
    'tools/downgrade/pipeline.py': {
        'STARTUP_POLLS', 'POLL_SECONDS', 'REQUEST_SECONDS', 'post', 'engine_library', 'compile_csharp',
        'PRIVATE_DETAILS', 'reproducible_assembly', 'COMPAT_SOURCES', 'COMPAT_MODULES', 'REWRITER_SOURCES',
        'PART_FOLDERS', 'check_parts', 'compat_path', 'compile_tools', 'STUBBED_ON', 'NATIVE_STUBBED_ON',
        'NATIVE_REDIRECTS', 'ROOTS', 'OPTIONAL_ROOTS', 'rewrite_assemblies', 'IL2CPP_CHECKS', 'link_check',
        'load_check', 'build', 'check_build_output', 'save_code_stage', 'log_build_steps', 'editor_has_open',
        'warn_stale_plugins', 'LAYOUT', 'NON_CODE_INPUTS', 'serialized_layout', 'non_code_inputs', 'build_inputs',
        'changed_inputs', 'quickcode_check', 'CODE_STAGE', 'LINKER_XML', 'linker_xmls', 'logged_arguments',
        'keep_linker_inputs', 'quick_code', 'replay_code_steps', 'copy_whole', 'NATIVE_PLUGINS', 'native_plugins',
        'boot_config', 'LOG_KEYS', 'SUMMARY_LINES', 'SUMMARY_WIDTH', 'summarize_log', 'VITA_TITLE_ID', 'VITA_FTP',
        'VITA_COMMANDS', 'vita_app_files', 'VITA_PATCHER_USSE_OFFSET', 'VITA_PATCHER_USSE_UNITY',
        'VITA_PATCHER_USSE_BYTES', 'patcher_usse', 'VITA_ARTWORK', 'PACKAGE_CHUNK', 'VPK_DATE', 'package_vita',
        'writes_vita_build', 'check_lock',
    },
    'tools/downgrade/common.py': {
        'no_crash_dialogs', 'LONGEST_IL2CPP_FILE', 'MAX_PATH', 'MAX_ROOT', 'root_too_long', 'VITA_HOST', 'vita_host',
        'CECIL_VERSION', 'CECIL_SHA256', 'CECIL', 'CECIL_URL', 'mono_cecil', 'CSC', 'download', 'DOWNLOAD_ATTEMPTS',
        'fetch', 'describe_switches', 'log',
    },
}  # fmt: skip


def git(*args, cwd=ROOT, check=True):
    result = subprocess.run(
        ['git', '-C', str(cwd), *args], capture_output=True, text=True, encoding='utf-8', errors='replace', check=False
    )
    if check and result.returncode:
        raise RuntimeError(f'git {" ".join(args)}: {result.stderr.strip()}')
    return result.stdout


def file_kind(path):
    """DATA, CODE, NEUTRAL or MIXED for a repository-relative path."""
    return next(kind for pattern, kind in FILE_STAGES if fnmatch.fnmatchcase(path, pattern))


def definitions(text):
    """Map top-level definitions and other statements to their ASTs, without source positions."""
    try:
        tree = ast.parse(text)
    except SyntaxError:
        return {'<unparsable>': text}
    found = {}
    other = []
    for node in tree.body:
        if isinstance(node, (ast.FunctionDef, ast.AsyncFunctionDef, ast.ClassDef)):
            found[node.name] = found.get(node.name, '') + ast.dump(node)
        elif isinstance(node, (ast.Assign, ast.AnnAssign, ast.AugAssign)):
            targets = node.targets if isinstance(node, ast.Assign) else [node.target]
            for target in targets:
                if isinstance(target, ast.Name):
                    found[target.id] = found.get(target.id, '') + ast.dump(node)
                else:
                    other.append(ast.dump(node))
        elif not (isinstance(node, ast.Expr) and isinstance(node.value, ast.Constant) and isinstance(node.value.value, str)):
            other.append(ast.dump(node))
    found['<module statements>'] = '\n'.join(other)
    return found


def changed_definitions(before, after):
    a, b = definitions(before), definitions(after)
    return sorted(name for name in a.keys() | b.keys() if a.get(name) != b.get(name))


def show(commit, path):
    """A file's text at a commit ('' if it isn't there)."""
    result = subprocess.run(['git', '-C', str(ROOT), 'show', f'{commit}:{path}'], capture_output=True, check=False)
    return result.stdout.decode('utf-8', errors='replace') if not result.returncode else ''


def classify(old, new):
    """[(path, kind, detail)] of every file that differs between two commits; kind DATA, CODE or NEUTRAL (a MIXED
    file resolved by its changed definitions)."""
    out = []
    for path in filter(None, git('diff', '--name-only', '-z', '--no-renames', old, new, '--').split('\0')):
        kind = file_kind(path)
        detail = ''
        if kind == MIXED:
            names = changed_definitions(show(old, path), show(new, path))
            data_side = [n for n in names if n not in MIXED_CODE_SIDE[path]]
            kind = DATA if data_side else CODE
            detail = ', '.join(data_side or names)
        out.append((path, kind, detail))
    return out


# --------------------------------------------------------------------------- the snapshot's marker

SNAPSHOT_ENV = 'RUB_BUILD_SNAPSHOT'
MARKER = 'rub-build-snapshot.json'  # in the snapshot tree's own git folder (.git/worktrees/<name>/)


def git_dir(root=ROOT):
    return Path(git('rev-parse', '--absolute-git-dir', cwd=root).strip())


def dirty(root=ROOT):
    """Changed tracked files, including paths Git was told to skip, and extra source files in the tree."""
    status = git('status', '--porcelain', '-z', '--no-renames', '--untracked-files=no', cwd=root)
    hidden = git('ls-files', '-v', '-z', cwd=root)
    extras = git(
        'status', '--porcelain', '-z', '--no-renames', '--untracked-files=all', '--ignored=matching', '--', '.',
        ':(exclude)work', ':(exclude)builds', ':(exclude)artifacts', ':(exclude)tools/external', ':(exclude).venv',
        ':(exclude,glob)**/__pycache__/**', cwd=root,
    )
    shared = {'work', 'builds', 'artifacts', 'tools/external', '.venv'}
    return sorted({
        *[x[3:] for x in status.split('\0') if x],
        *[x[2:] for x in hidden.split('\0') if x and (x[0].islower() or x[0] == 'S')],
        *[x[3:] for x in extras.split('\0') if x.startswith(('?? ', '!! '))
          and x[3:].rstrip('/') not in shared and not x.endswith('__pycache__/')],
    })


def write_marker(root, commit):
    (git_dir(root) / MARKER).write_text(json.dumps({'root': str(root), 'commit': commit}), encoding='utf-8')


def snapshot_commit(root=ROOT):
    """The commit, when this checkout is a build snapshot that snapshot_build.py set up and runs (see the module
    docstring); None when RUB_BUILD_SNAPSHOT doesn't name it. Stops when it names it but the tree isn't that
    commit's clean checkout."""
    if os.environ.get(SNAPSHOT_ENV) != str(root):
        return None
    try:
        marker = json.loads((git_dir(root) / MARKER).read_text(encoding='utf-8'))
    except (OSError, ValueError, RuntimeError):
        sys.exit(f'{SNAPSHOT_ENV}={root}, but the tree has no build snapshot marker: only snapshot_build.py runs it')
    head = git('rev-parse', 'HEAD', cwd=root).strip()
    if marker.get('root') != str(root) or marker.get('commit') != head:
        sys.exit(f'build snapshot {root}: its marker {marker} is not this tree at HEAD {head}')
    if changed := dirty(root):
        sys.exit(f'build snapshot {root}: files differ from {head[:12]}: {", ".join(changed[:10])}')
    return head


# --------------------------------------------------------------------------- the build's record

INFO = 'build-info.txt'  # in the build folder, so in the VPK (app0:build-info.txt): the commits it was built from
RECORD = 'build-record.json'  # in the build folder, left out of the VPK: what a code-only build checks against


def source():
    """{'commit', 'dirty', 'snapshot'} of the checkout these tools run from."""
    commit = git('rev-parse', 'HEAD').strip()
    changed = dirty()
    return {'commit': commit, 'dirty': changed, 'snapshot': os.environ.get(SNAPSHOT_ENV) == str(ROOT)}


def label(part):
    """A record part's commit as the info file and the Log name it: the short hash, +dirty with local edits."""
    if not part:
        return 'unknown'
    return (
        part['commit'][:12] + ('+dirty' if part.get('dirty') else '') + (' (snapshot)' if part.get('snapshot') else '')
    )


def read_record(out):
    try:
        return json.loads((Path(out) / RECORD).read_text(encoding='utf-8'))
    except (OSError, ValueError):
        return {}


def write_record(out, record):
    """The record and the info file the VPK carries (no times in it: two packagings of a build stay the same)."""
    out = Path(out)
    with tempfile.NamedTemporaryFile(dir=out, delete=False) as file:
        file.write(json.dumps(record, indent=1, sort_keys=True).encode('utf-8'))
    temp = Path(file.name)
    try:
        temp.replace(out / RECORD)
    finally:
        temp.unlink(missing_ok=True)
    lines = ['Rubinite for PS Vita', f'data {label(record.get("data"))}', f'code {label(record.get("code"))}']
    (out / INFO).write_bytes(('\n'.join(lines) + '\n').encode('ascii'))
