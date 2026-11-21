"""Line-ending-safe edits: uv run python -I tools/console/edit.py <file> <script.py>; the script gets `s` (text with \n) and sets it."""
import sys
p=sys.argv[1]
b=open(p,'rb').read()
crlf=b'\r\n' in b
s=b.decode('utf-8').replace('\r\n','\n')
ns={'s':s}
exec(open(sys.argv[2],encoding='utf-8').read(), ns)
s=ns['s']
if crlf: s=s.replace('\n','\r\n')
open(p,'wb').write(s.encode('utf-8'))
