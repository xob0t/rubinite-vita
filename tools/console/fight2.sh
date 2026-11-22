#!/bin/bash
# One console run under the vita-device lock: $1 = run name ($RUNS/<name>.*), $2 = seconds, rest = probe flags.
# RUNS: where the run's files go (default work/scratch, relative to this checkout).
# SESSION=session.sh (quit, sync builds/, launch) or session_nosync.sh (launch what is installed; default), from
# tools/console. A -rub-shot path ux0:data/rub/<file>.png is pulled to work/shots/<name>-<file>.png afterwards.
# Afterwards: summarize.py and nre_sites.py on the log (NRE_MODULE: the run's symbols module; default
# work/scratch/sym-normal/il2CppAssemblies.suprx). Console owner only (docs/worktrees.md).
cd "$(dirname "$0")/../.."  # this checkout (tools/console/..)
[ -f .git ] && { echo "$0: console owner only, from the main checkout; this is a linked worktree (docs/worktrees.md)"; exit 1; }
[ "$#" -ge 2 ] || { echo "usage: $0 <name> <seconds> [flags...]" >&2; exit 2; }
name=$1; secs=$2; shift 2
R=${RUNS:-work/scratch}
mkdir -p "$R"
# A run named in $RUNS/skip-runs.txt is skipped (to reorder a running batch).
grep -Fqx -- "$name" "$R/skip-runs.txt" 2>/dev/null && { echo "skipped $name"; exit 0; }
S=${SESSION:-session_nosync.sh}
uv run tools/downgrade/lock.py run vita-device "rubinite: $name" --wait 7200 -- bash -c '
  session=$1; out=$2; name=$3; secs=$4; shift 4
  bash "$session" "$out" "$secs" "$@" || exit $?
  pulls=()
  while IFS= read -r path; do
    file=${path##*/}
    pulls+=("ux0:/data/rub/$file" "work/shots/$name-$file")
  done < <(printf "%s\n" "$@" | grep -o "ux0:data/rub/[A-Za-z0-9_.-]*\.png" | sort -u)
  if ((${#pulls[@]})); then uv run python tools/console/pull.py "${pulls[@]}"; fi
' fight2 "tools/console/$S" "$R/$name" "$name" "$secs" "$@" > "$R/$name.outer" 2>&1 || exit $?
uv run python -I tools/console/summarize.py "$R/$name.log" || exit $?
uv run python -I tools/console/nre_sites.py "$R/$name.log" "${NRE_MODULE:-work/scratch/sym-normal/il2CppAssemblies.suprx}" | head -12 | cut -c1-200
