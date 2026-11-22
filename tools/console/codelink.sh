#!/bin/sh
# The code stage, then the link stage, under the build lock; stops at a failure.
cd "$(dirname "$0")/../.."  # this checkout (tools/console/..)
[ -f .git ] && { echo "$0: build owner only, from the main checkout; this is a linked worktree (docs/worktrees.md)"; exit 1; }
sh tools/console/code.sh | head -2
if grep -qE "error CS|failed" work/scratch/code.out; then grep -E "error CS|failed" work/scratch/code.out | head; exit 1; fi
grep -E '^(UNRESOLVED|NO MATCH)' artifacts/downgrade/rewrite-2018.2.19f1-vita.log | head
uv run tools/downgrade/lock.py run vita-build "rubinite-agent: link" --wait 600 -- uv run tools/downgrade/pipeline.py link > work/scratch/link.out 2>&1
rc=$?
tail -2 work/scratch/link.out
exit "$rc"
grep -v "^\s*at \|^C:" artifacts/downgrade/il2cpp-vita.log | grep -v '^$' | head -4 | cut -c1-400
