#!/bin/bash
# code + link + project + the builder's code module only, under one vita-build hold; log to work/scratch/codemodule.out
cd "$(dirname "$0")/../.."  # this checkout (tools/console/..)
[ -f .git ] && { echo "$0: build owner only, from the main checkout; this is a linked worktree (docs/worktrees.md)"; exit 1; }
case ",${RUB_LOCKS:-}," in
  *,vita-build,*) ;;
  *) exec uv run tools/downgrade/lock.py run vita-build "rubinite-agent: $(basename "$0")" --wait 600 -- bash "tools/console/$(basename "$0")" "$@" ;;
esac
P="uv run tools/downgrade/pipeline.py"
set -e -o pipefail
echo "start $(date +%T)"
$P code 2>&1 | tail -4
grep -E '^(UNRESOLVED|NO MATCH)' artifacts/downgrade/rewrite-2018.2.19f1-vita.log | head || true
grep -E 'redirect File.Replace' artifacts/downgrade/rewrite-2018.2.19f1-vita.log | head -2 || true
echo "code done $(date +%T)"
$P link 2>&1 | tail -2
echo "link done $(date +%T)"
$P project 2>&1 | tail -3
echo "project done $(date +%T)"
cd tools/builder && uv run il2cpp.py 2>&1 | tail -15
echo "il2cpp done $(date +%T)"
