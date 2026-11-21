"""Append one Log line to work/HANDOFF.md: uv run python -I tools/console/logline.py <file-with-the-line>; keeps the last line's EOL."""
import sys
from pathlib import Path
p=Path(__file__).resolve().parents[2] / 'work' / 'HANDOFF.md'
b=open(p,'rb').read()
eol=b'\r\n' if b.endswith(b'\r\n') else b'\n'
if not b.endswith(b'\n'): b+=eol
line=open(sys.argv[1],encoding='utf-8').read().strip()
open(p,'wb').write(b+line.encode('utf-8')+eol)
