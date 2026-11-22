#!/bin/sh
# build + package only (data change, same code module), under the caller's vita-build hold (round 4)
cd "$(dirname "$0")/../.."  # this checkout (tools/console/..)
[ -f .git ] && { echo "$0: build owner only, from the main checkout; this is a linked worktree (docs/worktrees.md)"; exit 1; }
case ",${RUB_LOCKS:-}," in
  *,vita-build,*) ;;
  *) exec uv run tools/downgrade/lock.py run vita-build "rubinite-agent: $(basename "$0")" --wait 600 -- bash "tools/console/$(basename "$0")" "$@" ;;
esac
P="uv run tools/downgrade/pipeline.py"
set -e
echo "start $(date +%T)"
$P build > work/scratch/bp-build.out 2>&1; tail -4 work/scratch/bp-build.out
echo "build done $(date +%T)"
$P package > work/scratch/bp-package.out 2>&1; tail -2 work/scratch/bp-package.out
echo "package done $(date +%T)"
