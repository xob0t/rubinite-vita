"""Name the managed methods of the RUB_NRE sites in a console log (tools/builder/il2cpp.py, CODEGEN_HEADER).

    uv run python -I tools/console/nre_sites.py <log> [module]

module: the build's SymbolFiles/il2CppAssemblies.suprx; it must be the module the log's run ran. Without it: the copy
kept in work/symbols/ for the module sha256 the log's result lists (tools/downgrade/build_symbols.py), else builds/ with
a warning. Prints each site's count, first time and method, most frequent first.
"""

import collections
import re
import subprocess
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
PSP2BIN = Path(r'C:\vitasdk\sdk\host_tools\build\bin\psp2bin.exe')
REF_NAME = 'il2cpp::vm::Exception::RaiseNullReferenceException(Il2CppSequencePoint*)'


def main():
    log = Path(sys.argv[1])
    if len(sys.argv) > 2:
        module = Path(sys.argv[2])
    else:
        sys.path.insert(0, str(ROOT / 'tools' / 'downgrade'))
        import build_symbols

        module = build_symbols.for_log(log)
        if module is None:
            module = ROOT / 'builds/rub-2018.2.19f1-vita/SymbolFiles/il2CppAssemblies.suprx'
            print(f"WARNING: no kept symbols for this log's build (no result beside it, or not kept): {module.relative_to(ROOT)}")
        else:
            print(f'symbols: {module.relative_to(ROOT)}')
    symbols = subprocess.run([PSP2BIN, str(module), '-dsy', '-c'], capture_output=True, text=True, errors='replace').stdout
    ref_symbol = next(int(line.split()[0], 16) for line in symbols.splitlines()
                      if line.endswith(' ' + REF_NAME) and 'branch shim' not in line)
    sites = collections.Counter()
    first = {}
    for line in log.read_text(encoding='utf-8', errors='replace').splitlines():
        m = re.search(r'RUB_NRE site=([0-9a-f]+) ref=([0-9a-f]+)', line)
        if not m:
            continue
        offset = (int(m[1], 16) - int(m[2], 16) + ref_symbol - 4) & ~1  # the call instruction, before the return address
        sites[offset] += 1
        first.setdefault(offset, line.split(' ', 1)[0])
    if not sites:
        print('no RUB_NRE sites in the log')
        return
    import bisect
    text = []
    for line in symbols.splitlines():
        parts = line.split(None, 3)
        if len(parts) == 4 and parts[0].startswith('0x') and parts[1] in ('T', 't') and 'branch shim' not in parts[3]:
            text.append((int(parts[0], 16) & ~1, int(parts[2], 16), parts[3]))
    text.sort()
    starts = [t[0] for t in text]
    names = {}
    for offset in sites:
        i = bisect.bisect_right(starts, offset) - 1
        if i >= 0:
            a, size, name = text[i]
            names[offset] = f'{name} +0x{offset - a:x}' + ('' if offset < a + size else ' (past its end)')
    for offset, count in sites.most_common():
        print(f'{count:6d}  first {first[offset]:>8}  0x{offset:08x}  {names.get(offset, "?")}')


if __name__ == '__main__':
    main()
