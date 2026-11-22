#!/bin/sh
# code + link + project + full build + package, under one vita-build hold (round 3)
cd "$(dirname "$0")/../.."  # this checkout (tools/console/..)
[ -f .git ] && { echo "$0: build owner only, from the main checkout; this is a linked worktree (docs/worktrees.md)"; exit 1; }
case ",${RUB_LOCKS:-}," in
  *,vita-build,*) ;;
  *) exec uv run tools/downgrade/lock.py run vita-build "rubinite-agent: $(basename "$0")" --wait 600 -- bash "tools/console/$(basename "$0")" "$@" ;;
esac
P="uv run tools/downgrade/pipeline.py"
set -e
echo "start $(date +%T)"
$P code > work/scratch/fp2-code.out 2>&1; tail -3 work/scratch/fp2-code.out
grep -E '^(UNRESOLVED|NO MATCH)' artifacts/downgrade/rewrite-2018.2.19f1-vita.log | head || true
echo "code done $(date +%T)"
$P link > work/scratch/fp2-link.out 2>&1; tail -2 work/scratch/fp2-link.out
echo "link done $(date +%T)"
$P project > work/scratch/fp2-project.out 2>&1; grep -iE "shader graph fix|capped|error|warning" work/scratch/fp2-project.out | head -8 || true
echo "project done $(date +%T)"
$P build > work/scratch/fp2-build.out 2>&1; tail -4 work/scratch/fp2-build.out
echo "build done $(date +%T)"
$P package > work/scratch/fp2-package.out 2>&1; tail -2 work/scratch/fp2-package.out
mkdir -p work/scratch/self-normal && cp builds/rub-2018.2.19f1-vita/rub-2018.2.self work/scratch/self-normal/
echo "package done $(date +%T)"
