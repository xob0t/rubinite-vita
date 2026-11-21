"""Fetch console files: uv run python tools/console/pull.py <remote> <local> [<remote> <local>...]"""
import sys
from pathlib import Path
sys.path.insert(0, str(Path(__file__).resolve().parents[2] / 'tools' / 'downgrade'))
import vita
args = sys.argv[1:]
for remote, local in zip(args[::2], args[1::2]):
    try:
        Path(local).write_bytes(vita.read(remote))
        print('got', remote, '->', local)
    except Exception as e:
        print('failed', remote, e)
