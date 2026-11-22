"""Unit tests for the Windows lock protocol. All lock paths are in a temporary directory."""

import os
import subprocess
import sys
import tempfile
import time
import unittest
from pathlib import Path
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parent))
import lock  # noqa: E402


class Locks(unittest.TestCase):
    def setUp(self):
        scratch = lock.WORK / 'codex-infra'
        scratch.mkdir(parents=True, exist_ok=True)
        self.folder = Path(self.enterContext(tempfile.TemporaryDirectory(dir=scratch)))
        self.enterContext(patch.object(lock, 'WORK', self.folder))
        self.enterContext(patch.object(lock, 'SHARED_DEVICE_LOCK', self.folder / 'device.lock'))
        self.enterContext(patch.object(lock, 'POLL_SECONDS', 0.02))

    def test_protected_device_holder(self):
        with patch.object(lock, 'process_start', return_value=None):
            for holder in ('user: on the console', 'uSeR: testing', 'console: waiting for USER'):
                with self.subTest(holder=holder):
                    lock.path('vita-device').write_text(f'{holder} 12:00\npid 1234 1\n', encoding='utf-8')
                    lock.clear_stale('vita-device')
                    self.assertEqual(lock.take('vita-device', 'agent', 0), lock.NOT_TAKEN)
                    self.assertEqual(lock.release('vita-device', 'agent'), 1)
                    self.assertTrue(lock.path('vita-device').exists())

    def test_inherited_lock_name_cannot_override_a_protected_holder(self):
        path = lock.path('vita-device')
        with patch.dict(os.environ, {'RUB_LOCKS': 'vita-device', 'RUB_DEVICE_LOCK_PID': '42 2'}):
            path.write_text('user: manual hold 12:00\n', encoding='utf-8')
            self.assertFalse(lock.ours('vita-device'))
            path.write_text('user: another session 12:00\npid 41 1\n', encoding='utf-8')
            self.assertFalse(lock.ours('vita-device'))
            path.write_text('user: this session 12:00\npid 42 2\n', encoding='utf-8')
            with patch.object(lock, 'process_start', return_value=2):
                self.assertTrue(lock.ours('vita-device'))

    def test_uncertain_pid_is_kept_and_dead_pid_is_replaced(self):
        path = lock.path('pc-build')
        path.write_text('previous: legacy run 12:00\npid 1234 1\n', encoding='utf-8')
        with patch.object(lock, 'process_start', side_effect=PermissionError):
            self.assertEqual(lock.take('pc-build', 'next', 0), lock.NOT_TAKEN)
        with patch.object(lock, 'process_start', return_value=None):
            self.assertEqual(lock.take('pc-build', 'next', 0), 0)
        self.assertTrue(lock.holder_of('pc-build').startswith('next '))
        self.assertEqual(lock.release('pc-build', 'next'), 0)

    def test_release_only_the_expected_file(self):
        path = lock.path('pc-build')
        path.write_text(f'agent: live run 12:00\npid {os.getpid()} {lock.process_start(os.getpid())}\n', encoding='utf-8')
        with patch.object(lock.os, 'getpid', return_value=1234):
            self.assertEqual(lock.release('pc-build', 'agent'), 1)
        self.assertEqual(lock.release('pc-build', 'agent'), 0)
        path.write_text('agent: legacy manual hold 12:00\n', encoding='utf-8')
        self.assertEqual(lock.release('pc-build', 'agent'), 0)

    def test_release_uses_the_whole_lock_file(self):
        holder = 'agent: ' + 5000 * 'x'
        self.assertEqual(lock.take('pc-build', holder, 0, process=True), 0)
        self.assertEqual(lock.process_of('pc-build')[0], os.getpid())
        self.assertEqual(lock.release('pc-build', holder), 0)

    def test_reader_and_pc_build_share_the_domain(self):
        self.assertEqual(lock.take('vita-build', 'reader', 0, reader=True), 0)
        self.assertEqual(lock.take('pc-build', 'publisher', 0), 0)
        self.assertEqual(lock.take('vita-build', 'writer', 0), lock.NOT_TAKEN)

    def test_run_supervises_command_and_releases(self):
        script = (
            "import sys; sys.path.insert(0, 'tools/downgrade'); import lock; "
            "from pathlib import Path; lock.WORK = Path(sys.argv[1]); "
            "sys.exit(lock.run('pc-build', 'test wrapper', 0, [sys.executable, '-c', "
            "'import os; assert os.environ.get(\"RUB_LOCK\") == \"pc-build\"; raise SystemExit(9)']))"
        )
        command = [sys.executable, '-c', script, str(self.folder)]
        self.assertEqual(subprocess.run(command, timeout=10, check=False).returncode, 9)
        self.assertFalse(lock.path('pc-build').exists())

    def test_waiter_precedes_new_taker_in_other_process(self):
        self.assertEqual(lock.take('pc-build', 'initial', 0), 0)
        # Force the registered waiter to remain between polls when we release the initial holder.
        script = (
            "import sys; sys.path.insert(0, 'tools/downgrade'); import lock; "
            "from pathlib import Path; lock.WORK = Path(sys.argv[1]); lock.POLL_SECONDS = 0.5; "
            "sys.exit(lock.take('vita-build', 'earlier', 10))"
        )
        with subprocess.Popen([sys.executable, '-c', script, str(self.folder)]) as waiter:
            try:
                queue = self.folder / 'vita-build.lock.queue'
                deadline = time.monotonic() + 5
                while not list(queue.glob('*.wait')) and time.monotonic() < deadline:
                    time.sleep(0.01)
                self.assertTrue(list(queue.glob('*.wait')))
                self.assertEqual(lock.release('pc-build', 'initial'), 0)
                self.assertEqual(lock.take('pc-build', 'late', 0), lock.NOT_TAKEN)
                self.assertEqual(waiter.wait(timeout=5), 0)
                self.assertTrue(lock.holder_of('vita-build').startswith('earlier '))
            finally:
                if waiter.poll() is None:
                    waiter.kill()


if __name__ == '__main__':
    unittest.main()
