#!/bin/bash
# One console session: $1 = output prefix, $2 = seconds to let it run, rest = probe flags.
out=$1; wait=$2; shift 2
case "$wait" in ''|*[!0-9]*) echo "seconds must be a non-negative integer" >&2; exit 2 ;; esac
V="uv run tools/downgrade/vita.py"
$V args -- "$@" > "$out.session" 2>&1 || exit $?
$V launch >> "$out.session" 2>&1 || exit $?
echo "launched $(date +%T)" >> "$out.session"
for i in $(seq 1 "$((10#$wait / 30))"); do
  sleep 30
  $V do "nosleep on; screen on" > /dev/null 2>&1
  $V perf > "$out.perf.$i" 2>&1
  if grep -q "app: none" "$out.perf.$i"; then none=$((none + 1)); else none=0; fi
  [ "$none" -ge 3 ] && { echo "app gone by $((i * 30)) s" >> "$out.session"; break; }
done
$V log > "$out.log" 2>&1
rc=$?
$V crashes >> "$out.session" 2>&1
if [ "${none:-0}" -ge 3 ]; then $V crashes --pull > "$out.crash" 2>&1; fi
$V quit >> "$out.session" 2>&1 || exit $?
exit "$rc"
