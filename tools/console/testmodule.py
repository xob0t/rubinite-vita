"""A private test code module from THIS checkout's tools/downgrade sources (a worktree's edits included), written
to work/<name>/ and never to work/bin, work/assemblies-*, the exported project or builds/. The generic form of the
agents' work/<agent>/rewrite.py + codemodule.py (perf3, autoplay, bugs), for an agent that edits the sources in
its own worktree (docs/worktrees.md).

    uv run tools/console/testmodule.py rewrite <name> [vita|windows] [--compile-only]
        the rewriter (work/<name>/bin/DowngradeAssemblies.exe) and RubCompat (work/<name>/bin/<platform>/
        RubCompat.dll) compiled from this checkout's sources; without --compile-only also the game's assemblies
        rewritten into work/<name>/assemblies (vita) or assemblies-windows, log work/<name>/rewrite-<platform>.log.
        Reads only: no lock needed.
    uv run tools/downgrade/lock.py run vita-build "<name>: test code module" --wait 3600 -- \\
        uv run tools/console/testmodule.py module <name>
        the PS Vita code module (il2CppAssemblies.suprx + metadata) of the exported project with work/<name>/
        assemblies and RubCompat swapped in for the project's plugins of the same names, into work/<name>/out.
        It uses the shared il2cpp work folder and object cache (work/builder/il2cpp): vita-build only.
        g_PSP2FileCount comes from builds/rub-<version>-vita (read only), the data build the module goes with.

A module only goes with the data build when no serialized type changed (new MonoBehaviour fields need a full
build by the build owner). Copy work/<name>/out/Media over a copy of builds/ to run it (see the perf3 and
autoplay batches in the HANDOFF Log); only the console owner syncs.
"""

import os
import re
import shutil
import subprocess
import sys
import time
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / 'tools' / 'downgrade'))
sys.path.insert(0, str(ROOT / 'tools' / 'builder'))


def folder(name):
    if not re.fullmatch(r'[A-Za-z0-9_-][A-Za-z0-9_.-]*', name) or os.path.isreserved(name) or name.endswith('.'):
        sys.exit(f'bad name {name!r}: one folder name under work/')
    import common

    reserved = {'bin', 'builder', 'scratch', 'scan-cache', 'decompiled', 'src', 'shaders', 'livearea', 'fmod-clips'}
    if name.lower() in reserved or name.lower().startswith(('assemblies-', 'rip-', 'rub-', 'link-')):
        sys.exit(f'work/{name} is pipeline state: pick another name')
    path = common.WORK / name
    if path.resolve() != common.WORK.resolve() / name:
        sys.exit(f'{path} is redirected outside its own folder')
    return path


def rewrite(name, platform, compile_only):
    import pipeline as pl
    from common import TARGET, WORK, default_game, game_data

    here = folder(name)
    bin_dir = here / 'bin'
    (bin_dir / platform).mkdir(parents=True, exist_ok=True)
    shutil.copy2(WORK / 'bin' / 'Mono.Cecil.dll', bin_dir / 'Mono.Cecil.dll')
    rewriter = bin_dir / 'DowngradeAssemblies.exe'
    sources = [str(p) for p in pl.REWRITER_SOURCES]
    cecil = f'/r:{bin_dir / "Mono.Cecil.dll"}'
    subprocess.run([str(pl.CSC), '/nologo', cecil, f'/out:{rewriter}', *sources], check=True)
    print('compiled', rewriter)
    compat = bin_dir / platform / 'RubCompat.dll'
    pl.engine_library(TARGET, compat, pl.COMPAT_SOURCES, pl.COMPAT_MODULES, ['RUB_VITA'] if platform == 'vita' else [])
    print('compiled', compat)
    if compile_only:
        return 0
    paths = pl.editor_paths(TARGET, platform)
    out = here / ('assemblies' if platform == 'vita' else f'assemblies-{platform}')
    if out.exists():
        shutil.rmtree(out)
    env = {**os.environ, **pl.build_switches(platform, ('code',)), 'RUB_API_VERSION': TARGET}
    plugins = game_data(default_game()) / 'Managed'
    command = [str(rewriter), str(plugins), str(out), str(compat), ','.join(pl.ROOTS), str(paths.bcl),
               str(paths.target_engine), str(paths.gui)]
    result = subprocess.run(
        command, env=env, capture_output=True, text=True, encoding='utf-8', errors='replace', check=False
    )
    log = here / f'rewrite-{platform}.log'
    log.write_text(result.stdout + result.stderr, encoding='utf-8')
    print('rewriter exit', result.returncode, '; log', log)
    for line in (result.stdout + result.stderr).splitlines():
        if line.startswith(('UNRESOLVED', 'NO MATCH', 'MISSING', 'Unhandled', '   at ')):
            print(line)
    if result.returncode:
        return 1
    stub = str(WORK / 'bin' / 'StubAssembly.exe')
    for assembly in pl.STUBBED_ON[platform]:
        target = out / f'{assembly}.dll'
        if target.exists():
            stubbed = target.with_name(target.stem + '.stub.dll')
            subprocess.run([stub, str(target), str(stubbed)], check=True, capture_output=True)
            stubbed.replace(target)
    for assembly in pl.NATIVE_STUBBED_ON[platform]:
        target = out / f'{assembly}.dll'
        stubbed = target.with_name(target.stem + '.stub.dll')
        redirect = ['--redirect', str(compat), pl.NATIVE_REDIRECTS[assembly]]
        subprocess.run([stub, str(target), str(stubbed), '--native-only', *redirect], check=True, capture_output=True)
        stubbed.replace(target)
    # The SpriteShape / 2D Animation stand-ins the code stage compiles (spriteshape_rules): the shared ones.
    for assembly in ('Unity.2D.SpriteShape.Runtime', 'Unity.2D.Animation.Runtime'):
        source = pl.rewritten_folder(TARGET, platform) / f'{assembly}.dll'
        if source.exists():
            shutil.copy2(source, out / f'{assembly}.dll')
    print('ok', len(list(out.glob('*.dll'))), 'assemblies in', out)
    return 0


def module(name):
    import lock

    if 'vita-build' not in lock.held_here():
        sys.exit('module uses the shared il2cpp cache: run it under lock.py run vita-build (see the docstring)')
    import il2cpp
    import paths

    if problem := paths.common.root_too_long():
        sys.exit(problem)
    here = folder(name)
    assemblies, out = here / 'assemblies', here / 'out'
    ours = {p.name: p for p in assemblies.glob('*.dll')}
    if not ours:
        sys.exit(f'no assemblies in {assemblies}: run rewrite {name} vita first')
    ours['RubCompat.dll'] = here / 'bin' / 'vita' / 'RubCompat.dll'
    original, swapped = il2cpp.project_plugins, []

    def project_plugins(project):
        found = []
        for p in original(project):
            if p.name in ours:
                swapped.append(p.name)
                found.append(ours[p.name])
            else:
                found.append(p)
        return found

    il2cpp.project_plugins = project_plugins
    inputs = il2cpp.gather(paths.PROJECT)
    count = il2cpp.file_count(paths.OUT, inputs)
    print(f'swapped {len(set(swapped))} plugins: {sorted(set(swapped))}')
    print(f'not in the project: {sorted(set(ours) - set(swapped))}')
    print('file count', count)
    start = time.time()
    times = il2cpp.build(out=out, project=paths.PROJECT, count=count)
    print(', '.join(f'{k} {v:.1f} s' if isinstance(v, float) else f'{k} {v}' for k, v in times.items()))
    print(f'{time.time() - start:.0f} s; module in {out}')
    return 0


def main(argv):
    if len(argv) < 2 or argv[0] not in ('rewrite', 'module'):
        sys.exit(__doc__)
    action, name, rest = argv[0], argv[1], argv[2:]
    if action == 'module':
        return module(name)
    platform = next((a for a in rest if a in ('vita', 'windows')), 'vita')
    return rewrite(name, platform, '--compile-only' in rest)


if __name__ == '__main__':
    sys.exit(main(sys.argv[1:]))
