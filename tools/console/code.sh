#!/bin/sh
# Runs the code stage under the build lock and summarizes the unresolved references.
cd "$(dirname "$0")/../.."  # this checkout (tools/console/..)
[ -f .git ] && { echo "$0: build owner only, from the main checkout; this is a linked worktree (docs/worktrees.md)"; exit 1; }
uv run tools/downgrade/lock.py run vita-build "rubinite-agent: code" --wait 600 -- uv run tools/downgrade/pipeline.py code > work/scratch/code.out 2>&1
rc=$?
tail -3 work/scratch/code.out
[ "$rc" -eq 0 ] || exit "$rc"
L=artifacts/downgrade/rewrite-2018.2.19f1-vita.log
grep -E '^UNRESOLVED' $L | sed -E 's/^UNRESOLVED [^ ]+ //' | sort -u > work/scratch/unresolved.txt
grep -E '^UNRESOLVED' $L | awk '{print $2}' | sort | uniq -c | sort -rn
echo "unique: $(wc -l < work/scratch/unresolved.txt)"
ls work/assemblies-2018.2.19f1-vita | tr '\n' ' '
