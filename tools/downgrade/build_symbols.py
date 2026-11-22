"""The game module's symbols, kept per build in work/symbols/ (not in git), so a log or a crash dump of an older build
still gets game names after builds/ (or a test module's folder) has been rebuilt.

    work/symbols/<code commit, 12>/il2CppAssemblies.suprx + symbols.json    each snapshot build (snapshot_build.py)
    work/symbols/module-<module sha256, 12>/...                             each test module the runner sends

symbols.json: the Media module's sha256 (what the runner's results list as build.module_sha256), its fingerprint (the
NID crash dumps list), the code commit when known, where it came from and when. Copies are about 70 MB; nothing is
dropped automatically (vita.py's artifacts/vita/symbols keeps only the last 5 synced).

    uv run python -I tools/downgrade/build_symbols.py list
    uv run python -I tools/downgrade/build_symbols.py find <module sha256 | fingerprint | commit>
"""

import hashlib
import json
import sys
import time
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
STORE = ROOT / 'work' / 'symbols'
NAME = 'il2CppAssemblies.suprx'
MODULE = Path('Media') / 'Modules' / NAME
SYMBOL_FILE = Path('SymbolFiles') / NAME
INDEX = 'symbols.json'


def sha256(path: Path):
    h = hashlib.sha256()
    with path.open('rb') as f:
        for chunk in iter(lambda: f.read(1 << 20), b''):
            h.update(chunk)
    return h.hexdigest()


def fingerprint(data: bytes):
    """The IL2CPP module's fingerprint (vita.py's): sce_module_info's at +0x34 from the name LIBIL2CPP_PRX at +4."""
    at = data.find(b'LIBIL2CPP_PRX\0')
    return int.from_bytes(data[at + 0x30 : at + 0x34], 'little') if at >= 4 else None


def entries():
    """Every kept copy: its index, with 'path' (the symbol file) added."""
    found = []
    for index in sorted(STORE.glob(f'*/{INDEX}')) if STORE.exists() else []:
        try:
            entry = json.loads(index.read_text(encoding='utf-8'))
        except ValueError:
            continue
        if (index.parent / NAME).exists():
            found.append({**entry, 'path': index.parent / NAME})
    return found


def find(module_sha256=None, fingerprint_=None, commit=None):
    """The kept symbol file for a module (by the Media module's sha256, its fingerprint or the code commit), or None."""
    for entry in entries():
        if module_sha256 and entry.get('module_sha256') == module_sha256:
            return entry['path']
        if fingerprint_ is not None and entry.get('fingerprint') == f'{fingerprint_:08x}':
            return entry['path']
    if commit:
        hits = [e for e in entries() if (e.get('commit') or '').startswith(commit)]
        if hits:
            return max(hits, key=lambda e: e.get('kept', ''))['path']
    return None


def keep(build: Path, commit=None, source=None, folder_name=None):
    """Copies build/SymbolFiles' module into work/symbols/ when it matches build/Media's module (same fingerprint).
    Returns the kept file, or None (no symbols, or a mismatch: the reason is printed). Already kept: no copy."""
    symbols, module = build / SYMBOL_FILE, build / MODULE
    if not symbols.exists() or not module.exists():
        print(f'build_symbols: {build} has no {SYMBOL_FILE.as_posix()} or no {MODULE.as_posix()}: nothing kept')
        return None
    data = symbols.read_bytes()
    kept_fp, sent_fp = fingerprint(data), fingerprint(module.read_bytes())
    if kept_fp is None or kept_fp != sent_fp:
        print(f'build_symbols: {build}: SymbolFiles do not match the module ({kept_fp} vs {sent_fp}): nothing kept')
        return None
    module_sha = sha256(module)
    if (hit := find(module_sha256=module_sha)) is not None:
        return hit
    name = folder_name or (commit[:12] if commit else f'module-{module_sha[:12]}')
    folder = STORE / name
    if (folder / INDEX).exists():  # the same commit built again: the module differs (psp2ld's link order)
        folder = STORE / f'{name}-{module_sha[:8]}'
    folder.mkdir(parents=True, exist_ok=True)
    part = folder / (NAME + '.part')
    part.write_bytes(data)
    part.replace(folder / NAME)
    entry = {'module_sha256': module_sha, 'fingerprint': f'{kept_fp:08x}', 'commit': commit,
             'source': source or str(build), 'kept': time.strftime('%Y-%m-%dT%H:%M:%S')}
    (folder / INDEX).write_text(json.dumps(entry, indent=1), encoding='utf-8')
    print(f'build_symbols: kept {folder.relative_to(ROOT).as_posix()} (module {module_sha[:12]}, fingerprint {kept_fp:08x})')
    return folder / NAME


def for_log(log: Path):
    """The symbol file for a runner log (work/console-results/[vita3k/<n>/]<request>/<run>.log): by the module sha256
    its result's build lists; else None."""
    result = log.parent.with_suffix('.json')
    try:
        build = json.loads(result.read_text(encoding='utf-8')).get('build') or {}
    except (OSError, ValueError):
        return None
    return find(module_sha256=build.get('module_sha256'))


def main():
    if len(sys.argv) >= 2 and sys.argv[1] == 'list':
        for e in entries():
            print(f'{e["path"].parent.name:28} module {e["module_sha256"][:12]}  fp {e["fingerprint"]}  '
                  f'commit {(e.get("commit") or "-")[:12]}  {e["kept"]}  {e["source"]}')
        return 0
    if len(sys.argv) == 3 and sys.argv[1] == 'find':
        key = sys.argv[2].lower()
        hit = (find(module_sha256=key) if len(key) == 64 else
               find(fingerprint_=int(key, 16)) if len(key) == 8 else None) or find(commit=key)
        print(hit or 'not kept')
        return 0 if hit else 1
    print(__doc__)
    return 2


if __name__ == '__main__':
    sys.exit(main())
