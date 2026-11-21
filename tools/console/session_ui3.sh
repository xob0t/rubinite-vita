#!/bin/bash
# UI check from the title menu, driven by the log: launch, wait for the title ("場景切換完成：TitleMenu"), 10 s more,
# then D-pad down (Settings), Cross, R1, R1, with -rub-shots every 3 s from probe time $SHOTS_FROM (default 45);
# then pull the shots the log names. (vitacompanion's Start never reaches the game, so the pause menu can't be opened.)
# $1 = out prefix, rest = flags.
out=$1; shift 1
V="uv run tools/downgrade/vita.py"
$V args -- "$@" -rub-input-log -rub-shots 3 ux0:data/rub/ui3 ${SHOTS_FROM:-45} > $out.session 2>&1
$V launch >> $out.session 2>&1
t0=$(date +%s)
press() { $V do "press $1; wait 150ms; release $1" >> $out.session 2>&1; echo "$(( $(date +%s) - t0 )) s: $1" >> $out.session; }
loaded=0
for i in $(seq 1 30); do
  sleep 10
  $V do "nosleep on; screen on" > /dev/null 2>&1
  $V log > $out.log 2>&1
  if grep -q "場景切換完成：TitleMenu" $out.log; then loaded=1; break; fi
done
echo "loaded=$loaded at $(( $(date +%s) - t0 )) s" >> $out.session
sleep 10
press down; sleep 3
press cross; sleep 6
press r1; sleep 5
press r1; sleep 5
press r1; sleep 5
$V log > $out.log 2>&1
$V quit >> $out.session 2>&1
mkdir -p work/shots
for p in $(grep -o 'RUB_DIAG screenshot [^ ]*\.png' $out.log | awk '{print $3}' | tr -d '\r'); do
  f=$(basename $p); r=$(echo $p | sed 's#ux0:data/#ux0:/data/#')
  uv run python tools/console/pull.py $r work/shots/$(basename $out)-$f >> $out.session 2>&1
done
