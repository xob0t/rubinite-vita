#!/bin/bash
# The smoke test (docs/emulator.md, "Smoke test"): several fight scenes at once on green's Vita3K, one instance each,
# with -rub-autoplay monkey (or fight, -m) -rub-god -rub-smoke (compat/Autoplay.cs); PASS/FAIL per scene from the game's
# 'RUB_SMOKE' line. From the repo root:
#   bash tools/console/smoke.sh [-a APP] [-s SECS] [-i "8 9 10 11 12"] [-e "extra flags"] [-r seed] [-m monkey|fight] [scenes...]
#     APP: an installed title ID whose code module has the smoke mode (default RUBI00008); SECS: fight seconds
#     (default 90); -i: the instances it may use (default 8-15; busy ones, per 'vita3k ps', are skipped, and so are
#     ones another agent holds: the lock vita3k-<n> or a fresh owner.txt, see below);
#     scenes: default GhostLevel BeastLevel NestlingLevel MasterLevel PlagueRootLevel; -m fight: the targeted fight
#     bot (the console's timing load) instead of the monkey, same watchdog, for checking it keeps every boss fighting
#     (python -I work/autoplay2/sum.py work/smoke/<stamp>/*.log for HP first/last and stuck lines).
# Logs: work/smoke/<stamp>/<scene>.log; exit status 1 when any scene FAILs or gives no result.
set -uo pipefail
cd "$(dirname "$0")/../.."
APP=RUBI00008; MODE=monkey; SECS=90; INST="8 9 10 11 12 13 14 15"; EXTRA=""; SEED=1
ORIG_ARGS=("$@")
while getopts "a:s:i:e:r:m:" o; do
  case $o in a) APP=$OPTARG ;; s) SECS=$OPTARG ;; i) INST=$OPTARG ;; e) EXTRA=$OPTARG ;; r) SEED=$OPTARG ;; m) MODE=$OPTARG ;; *) sed -n 2,9p "$0"; exit 2 ;; esac
done
shift $((OPTIND - 1))
SCENES=${*:-GhostLevel BeastLevel NestlingLevel MasterLevel PlagueRootLevel}
IMG=${VITA3K_IMG:-vita3k-headless-rw}
D() { echo "/opt/vita3k/inst/$1/ux0-data/rub"; }

busy=" $(ssh green vita3k ps | awk '{print $1}' | sed 's/^vita3k-//' | tr '\n' ' ') "
read -ra scenes <<< "$SCENES"
# Per-instance locks (tools/downgrade/lock.py 'vita3k-<n>', work/vita3k-<n>.lock): an agent that keeps an instance
# between runs holds its lock ('lock.py take vita3k-7 "perf4: ..."', released when done); smoke.sh skips held ones,
# then runs itself again inside 'lock.py run vita3k-<n>' for each instance it uses, so they are held for the whole
# smoke and freed however it ends. It also writes /opt/vita3k/inst/<n>/owner.txt on green (who, when) and skips an
# instance whose owner.txt names someone else and is under 20 minutes old. SMOKE_WHO: the owner name (default: the
# checkout's folder name).
WHO=${SMOKE_WHO:-$(basename "$(git rev-parse --show-toplevel 2>/dev/null || pwd)")}
LOCK=(uv run python tools/downgrade/lock.py)
if [[ -z ${SMOKE_INST_LOCKED:-} ]]; then
  owners=$(ssh green "cd /opt/vita3k/inst && for n in $INST; do [ -f \$n/owner.txt ] && [ \$(( \$(date +%s) - \$(stat -c %Y \$n/owner.txt) )) -lt 1200 ] && echo \"\$n \$(head -1 \$n/owner.txt)\"; done" 2>/dev/null)
  free=()
  for n in $INST; do
    [[ $busy == *" $n "* ]] && continue
    owner=$(awk -v n="$n" '$1 == n { $1 = ""; sub(/^ /, ""); print; exit }' <<< "$owners")
    if [[ -n $owner && $owner != "$WHO "* ]]; then echo "instance $n: skipped, owner.txt: $owner"; continue; fi
    if ! "${LOCK[@]}" wait "vita3k-$n" >/dev/null 2>&1; then echo "instance $n: skipped, $("${LOCK[@]}" status | grep "^vita3k-$n ")"; continue; fi
    free+=("$n")
    (( ${#free[@]} == ${#scenes[@]} )) && break
  done
  (( ${#free[@]} >= ${#scenes[@]} )) || { echo "only ${#free[@]} free instances (${free[*]}) for ${#scenes[@]} scenes; busy:$busy"; exit 2; }
  cmd=(bash "$0" "${ORIG_ARGS[@]}")
  for n in "${free[@]}"; do
    cmd=("${LOCK[@]}" run "vita3k-$n" "$WHO: smoke.sh $MODE $APP" -- "${cmd[@]}")
  done
  SMOKE_INST_LOCKED="${free[*]}" SMOKE_WHO="$WHO" "${cmd[@]}"; rc=$?
  (( rc == 75 )) && echo "an instance was taken meanwhile (lock.py exit 75): run smoke.sh again"
  exit $rc
fi
read -ra free <<< "$SMOKE_INST_LOCKED"
ssh green "cd /opt/vita3k/inst && for n in ${free[*]}; do mkdir -p \$n && echo '$WHO smoke.sh $MODE $APP' > \$n/owner.txt && date >> \$n/owner.txt; done"
OUT=work/smoke/$(date +%Y%m%d-%H%M%S); mkdir -p "$OUT"

declare -A inst result
start=$(date +%s)
for i in "${!scenes[@]}"; do
  s=${scenes[$i]}; n=${free[$i]}; inst[$s]=$n
  args="-rub-scene $s -rub-autoplay $([[ $MODE == fight ]] && echo fight || echo monkey) -rub-god -rub-smoke $SECS -rub-autoplay-seed $SEED -rub-heartbeat 5 -rub-mute $EXTRA"
  printf '%s' "$args" | ssh green "mkdir -p $(D $n) && cat > $(D $n)/args.txt && rm -f $(D $n)/log.txt"
  ssh green "vita3k -n $n stop >/dev/null 2>&1; VITA3K_IMG=$IMG nohup vita3k -n $n vnc $APP >/tmp/smoke-$n.out 2>&1 &"
  echo "$s on instance $n: $args"
done

deadline=$((start + SECS + 300))
left=${#scenes[@]}
while (( left > 0 )); do
  sleep 5
  for s in "${scenes[@]}"; do
    [[ -n ${result[$s]:-} ]] && continue
    n=${inst[$s]}
    line=$(ssh green "grep -a -m1 -E 'RUB_SMOKE (PASS|FAIL)' $(D $n)/log.txt 2>/dev/null")
    if [[ -z $line ]] && (( $(date +%s) < deadline )); then continue; fi
    [[ -z $line ]] && line="RUB_SMOKE FAIL timeout: no RUB_SMOKE line in $((SECS + 300)) s"
    result[$s]=$line; left=$((left - 1))
    sleep 1; ssh green "vita3k -n $n stop >/dev/null 2>&1"
    scp -q green:$(D $n)/log.txt "$OUT/$s.log" 2>/dev/null
    echo "$(( $(date +%s) - start )) s: $s done"
  done
done

fails=0
echo "== smoke ($MODE) $APP, ${SECS} s fights, $(( $(date +%s) - start )) s wall, logs $OUT"
for s in "${scenes[@]}"; do
  line=${result[$s]}; verdict=$(echo "$line" | grep -oE 'RUB_SMOKE (PASS|FAIL)' | cut -d' ' -f2)
  [[ $verdict == PASS ]] || fails=$((fails + 1))
  printf '%-16s %-4s %s\n' "$s" "$verdict" "$(echo "$line" | sed -E 's/^.*RUB_SMOKE (PASS|FAIL) //' | cut -c1-600)"
done
{ for s in "${scenes[@]}"; do echo "$s ${result[$s]}"; done; } > "$OUT/summary.txt"
exit $(( fails > 0 ))
