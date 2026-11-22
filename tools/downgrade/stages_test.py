"""Unit tests for stage classification and snapshot checks using only temporary repositories."""

import argparse
import os
import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parent))
sys.path.insert(0, str(Path(__file__).resolve().parents[1] / 'console'))
import snapshot_build  # noqa: E402
import stages  # noqa: E402


class Stages(unittest.TestCase):
    def setUp(self):
        scratch = stages.ROOT / 'work' / 'codex-infra'
        scratch.mkdir(parents=True, exist_ok=True)
        self.root = Path(self.enterContext(tempfile.TemporaryDirectory(dir=scratch)))
        self.git('init', '-q')
        self.git('config', 'user.email', 'test@example.invalid')
        self.git('config', 'user.name', 'Test')

    def git(self, *args):
        return stages.git(*args, cwd=self.root).strip()

    def write(self, name, text):
        path = self.root / name
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(text, encoding='utf-8')
        return path

    def commit(self):
        self.git('add', '.')
        self.git('commit', '-qm', 'test fixture')
        return self.git('rev-parse', 'HEAD')

    def classify(self, before, after):
        git = stages.git
        with patch.object(stages, 'ROOT', self.root), patch.object(stages, 'git', side_effect=lambda *a: git(*a, cwd=self.root)):
            return {path: kind for path, kind, _ in stages.classify(before, after)}

    def test_classifies_imports_module_mutations_and_unicode_paths(self):
        pipeline = 'tools/downgrade/pipeline.py'
        self.write(pipeline, 'import first as rules\nRIP_SETTINGS = {}\nRIP_SETTINGS["x"] = 1\n')
        before = self.commit()
        self.write(pipeline, 'import second as rules\nRIP_SETTINGS = {}\nRIP_SETTINGS["x"] = 2\n')
        import_change = self.commit()
        unicode_file = 'tools/downgrade/compat/caf\u00e9.cs'
        self.write(unicode_file, 'code')
        after = self.commit()
        self.assertEqual(self.classify(before, import_change), {pipeline: stages.DATA})
        self.assertEqual(self.classify(import_change, after), {unicode_file: stages.CODE})

    def test_keeps_code_only_definitions_code(self):
        common = 'tools/downgrade/common.py'
        self.write(common, 'MAX_PATH = 259\n')
        before = self.commit()
        self.write(common, 'MAX_PATH = 250\n')
        after = self.commit()
        self.assertEqual(self.classify(before, after), {common: stages.CODE})

    def test_detects_hidden_and_ignored_sources(self):
        path = 'tools/downgrade/compat/Old.cs'
        self.write('.gitignore', 'tools/downgrade/compat/Generated.cs\nwork/\n.venv/\n__pycache__/\n')
        self.write(path, 'checked in')
        head = self.commit()
        self.write('work/scratch.txt', 'ignored output')
        self.write('.venv/example', 'ignored venv')
        self.write('tools/downgrade/__pycache__/a.pyc', 'ignored cache')
        self.assertEqual(stages.dirty(self.root), [])
        stages.write_marker(self.root, head)
        self.enterContext(patch.dict(os.environ, {stages.SNAPSHOT_ENV: str(self.root)}))
        self.assertEqual(stages.snapshot_commit(self.root), head)
        self.git('update-index', '--assume-unchanged', path)
        self.write(path, 'working tree')
        self.write('tools/downgrade/compat/Generated.cs', 'globbed, ignored source')
        self.assertEqual(stages.dirty(self.root), [path.replace('Old.cs', 'Generated.cs'), path])
        with self.assertRaises(SystemExit):
            stages.snapshot_commit(self.root)

    def test_recorded_dirty_and_interrupted_builds_cannot_be_overridden(self):
        args = argparse.Namespace(data_commit='HEAD', assume_code=[])
        self.write('Media/level0', 'fixture')
        for record in ({'data': {'commit': 'HEAD', 'dirty': ['asset.py']}}, {'data_build_in_progress': True}):
            with patch.object(stages, 'read_record', return_value=record), self.assertRaises(SystemExit):
                snapshot_build.code_only_check(args, 'HEAD', self.root)

    def test_snapshot_output_copies_and_detaches_data(self):
        source = self.write('base/Media/level0', 'original')
        output = self.root / 'out'
        snapshot_build.copy_base(source.parents[1], output)
        copied = output / 'Media' / source.name
        self.assertFalse(os.path.samefile(source, copied))
        linked = copied.with_name('legacy')
        os.link(source, linked)
        self.assertTrue(os.path.samefile(source, linked))
        snapshot_build.detach_shared_files(output)
        linked.write_text('new', encoding='utf-8')
        self.assertEqual(source.read_text(encoding='utf-8'), 'original')

    def test_translated_project_link_inputs_are_checked(self):
        project = self.root / 'project'
        inputs = self.write('project/Assets/link.xml', '<linker/>')
        expected = snapshot_build.project_link_inputs(project)
        self.write('project/Assets/picture.png', 'unrelated to the linker')
        self.assertEqual(snapshot_build.project_link_inputs(project), expected)
        inputs.write_text('<linker><assembly/></linker>', encoding='utf-8')
        found = snapshot_build.project_link_inputs(project)
        self.assertNotEqual(found, expected)
        self.write('Media/level0', 'fixture')
        args = argparse.Namespace(data_commit=None, assume_code=[])
        data = {'commit': 'HEAD', 'project_link_inputs': expected}
        with patch.object(stages, 'read_record', return_value={'data': data}), patch.object(
            snapshot_build, 'project_link_inputs', return_value=found
        ), self.assertRaisesRegex(SystemExit, 'shared translated project differs'):
            snapshot_build.code_only_check(args, 'HEAD', self.root)

    def test_worktree_remove_only_unlinks_the_junction(self):
        import _winapi

        sys.path.insert(0, str(stages.ROOT / 'tools'))
        import worktree

        payload = self.write('shared/untouched', 'keep')
        checkout = self.root / 'tree'
        checkout.mkdir()
        _winapi.CreateJunction(str(payload.parent), str(checkout / 'work'))
        with patch.object(worktree, 'ROOT', checkout), patch.object(worktree, 'SHARED', ('work',)):
            self.assertEqual(worktree.remove(), 0)
        self.assertTrue(payload.is_file())
        self.assertFalse((checkout / 'work').exists())

    def test_path_guard_counts_windows_utf16_units(self):
        common = snapshot_build.common
        self.assertEqual(common.MAX_ROOT, 72)
        self.assertEqual(common.root_too_long(extracting=True, root='a' * 70 + '\U0001f600'), '')
        self.assertTrue(common.root_too_long(extracting=True, root='a' * 71 + '\U0001f600'))

    def test_slot_uses_the_72_character_limit_and_requires_a_name(self):
        prefix = len(str(snapshot_build.SLOTS)) + 1
        length = snapshot_build.common.MAX_ROOT - prefix
        self.assertEqual(snapshot_build.snapshot_slot('s' * length).name, 's' * length)
        for name in ('s' * (length + 1), '..', 'nested/slot', 'CON'):
            with self.assertRaises(SystemExit):
                snapshot_build.snapshot_slot(name)


if __name__ == '__main__':
    unittest.main()
