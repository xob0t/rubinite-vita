#!/bin/bash
# UI check driven by the log: launch, wait until the game's loader has loaded the scene (the log says
# "<scene> through the game's"), 35 s more, then pause (Start), D-pad down x2, Cross (Settings), R1, R1, with
# -rub-shots every 3 s (from probe time $SHOTS_FROM, default 80); then pull the shots the log names.
# $1 = out prefix, $2 = scene, rest = flags.
out=$1; scene=$2; shift 2
V="uv run tools/downgrade/vita.py"
$V args -- "$@" -rub-scene $scene -rub-input-log -rub-shots 3 ux0:data/rub/ui2 ${SHOTS_FROM:-80} > $out.session 2>&1
$V launch >> $out.session 2>&1
t0=$(date +%s)
press() { $V do "press $1; wait 150ms; release $1" >> $out.session 2>&1; echo "$(( $(date +%s) - t0 )) s: $1" >> $out.session; }
loaded=0
for i in $(seq 1 30); do
  sleep 10
  $V do "nosleep on; screen on" > /dev/null 2>&1
  $V log > $out.log 2>&1
  if grep -q "$scene through the game's" $out.log; then loaded=1; break; fi
done
echo "loaded=$loaded at $(( $(date +%s) - t0 )) s" >> $out.session
sleep 35
press start; sleep 4
press down; sleep 2
press down; sleep 3
press cross; sleep 6
press r1; sleep 6
press r1; sleep 6
$V log > $out.log 2>&1
$V quit >> $out.session 2>&1
mkdir -p work/shots
for p in $(grep -o 'RUB_DIAG screenshot [^ ]*\.png' $out.log | awk '{print $3}' | tr -d '\r'); do
  f=$(basename $p); r=$(echo $p | sed 's#ux0:data/#ux0:/data/#')
  uv run python tools/console/pull.py $r work/shots/$(basename $out)-$f >> $out.session 2>&1
done
