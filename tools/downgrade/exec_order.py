"""The game's script execution orders, for the plugin metas the project stage writes.

The export's plugin metas have `executionOrder: {}`, so every script ran at order 0 in the port: InControlManager
(-100) could set up after ApplicationCore and clear the game's action sets, GamePlayCore (-470) didn't run first,
the camera/sprite followers (10000-11000) didn't run last. The game's player keeps each class's order in its
MonoScript (m_ExecutionOrder, globalgamemanagers.assets); a 2018.2 plugin's importer keeps them per DLL in its
meta, keyed by the class's full name, which is where the editor and the builder (managers.execution_order) read
them.
"""

import re
from functools import cache
from pathlib import Path


@cache
def game_orders(data: Path) -> dict:
    """{assembly name without .dll: {full class name: order}} of the game's non-zero orders."""
    import UnityPy

    env = UnityPy.load(str(data / 'globalgamemanagers.assets'))
    orders = {}
    for obj in env.objects:
        if obj.type.name != 'MonoScript':
            continue
        tree = obj.read_typetree()
        order = int(tree.get('m_ExecutionOrder') or 0)
        if not order:
            continue
        assembly = re.sub(r'\.dll$', '', tree.get('m_AssemblyName') or '')
        namespace = tree.get('m_Namespace') or ''
        name = f'{namespace}.{tree["m_ClassName"]}' if namespace else tree['m_ClassName']
        orders.setdefault(assembly, {})[name] = order
    return orders


def with_orders(meta: bytes, orders: dict) -> bytes:
    """A PluginImporter meta with its executionOrder map set to orders (the meta's own line endings kept)."""
    if not orders:
        return meta
    text = meta.decode('utf-8')
    eol = '\r\n' if '\r\n' in text else '\n'
    block = f'  executionOrder:{eol}' + ''.join(f'    {name}: {order}{eol}' for name, order in sorted(orders.items()))
    text, count = re.subn(r'^  executionOrder: \{\}\r?\n', lambda _: block, text, count=1, flags=re.MULTILINE)
    if count != 1:
        raise ValueError('plugin meta without an empty executionOrder')
    return text.encode('utf-8')
