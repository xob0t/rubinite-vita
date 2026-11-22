"""Take, release or hold a lock in work/ atomically, so jobs that run at the same time (builds, console runs)
don't collide.

    uv run tools/downgrade/lock.py take <name> "<holder: purpose>" [--wait SECONDS]
    uv run tools/downgrade/lock.py release <name> "<holder>"                         # removes it only if you hold it
    uv run tools/downgrade/lock.py run <name> "<holder: purpose>" [--wait SECONDS] -- <command...>
    uv run tools/downgrade/lock.py wait <name> [--wait SECONDS]   # exit 0 once it is free (not taken)
    uv run tools/downgrade/lock.py status

<name> is vita-device, vita-build, pc-build or vita3k-<n> (green's Vita3K instance n, for agents that keep an
instance between runs and for tools/console/smoke.sh; work/vita3k-<n>.lock). --wait is how long take, run and wait wait for the lock;
the default, 0, fails at once and says who holds it and since when. All three exit 75 when the lock
stayed held. Taking publishes a complete lock file without replacing an existing one. Conflicting takers queue
in arrival order. Release checks that the file still names you before removing it.

Only one pipeline.py runs at a time, whatever the platform: a build lock (vita-build, pc-build)
counts as taken only while the other one is free; if the other appears right after, ours is
released again and the wait goes on. vita.py's sync, install and seed (and run, before it quits the
game) hold vita-build too while they read the PS Vita build, so no build rewrites the files they
upload. They hold it as a reader (a "reader" line in the lock file): a reader and pc-build don't wait
for each other, since a PC build never writes the PS Vita build; a vita-build taker (a build or
quickcode) waits for the reader as for any holder, and wait vita-build too. So a job that writes the
PS Vita build (pipeline.py build --platform vita, package, quickcode) runs under vita-build, never
pc-build: pipeline.py stops otherwise. "Reader" is only about pc-build: two readers still exclude
each other, as two holders of one lock do (a seed during a 30-minute install waits, then stops).

`run` takes the lock, runs the command and releases the lock however the command ends; it exits
with the command's code, 130 after Ctrl+C, or 75 if the lock was not taken in time. Ctrl+C reaches
the command too, and run waits for it to end its own way (vita.py finishes the file it is sending:
an FTP transfer cut off mid-way hangs the console's FTP server); Ctrl+Break ends both at once. The
command and everything it starts run in a Windows job that ends with lock.py: if lock.py is killed
(a shell or an agent's tool stopping it), the Unity editor it started doesn't go on building
unsupervised, and the lock, which names lock.py's process, counts as free once that process is gone
(take removes it). The command sees RUB_LOCKS, the names of all the runs it is in, which
pipeline.py and vita.py check (held_here, ours: a sync inside `lock.py run vita-build`
is the build's own), and RUB_LOCK=<name>, the innermost run's, which build.py checks. For example, a
Windows Mono player (pipeline.py's default platform is the PS Vita, whose stages run the same way
under vita-build):

    uv run tools/downgrade/lock.py run pc-build "user: mono build" --wait 3600 -- \\
        bash -c "uv run tools/downgrade/pipeline.py project --platform windows && \\
                 uv run tools/downgrade/pipeline.py build --platform windows"

The time spent waiting counts against whatever limits the caller's own run time; docs/vita.md ("Code
changes without a full build") says how to queue in short steps with wait.

A person at the console holds vita-device under the name "user" ("user: <purpose>", any case);
jobs use their own names and wait for a person as for any holder.
"""

import argparse
import ctypes
import math
import os
import re
import subprocess
import tempfile
import sys
import time
from contextlib import contextmanager
from pathlib import Path

import msvcrt

import winapi

WORK = Path(__file__).resolve().parents[2] / 'work'
LOCKS = ('vita-device', 'vita-build', 'pc-build')
INSTANCE_LOCK = re.compile(r'vita3k-\d+')  # one Vita3K instance on green
BUILD_LOCKS = ('vita-build', 'pc-build')
NOT_TAKEN = 75  # exit code of take, run and wait when the lock stayed held (EX_TEMPFAIL)
INTERRUPTED = 130  # exit code of `run` after Ctrl+C
POLL_SECONDS = 5
# The console is one for every port on this machine: its lock is shared (the other ports' lock.py use the same
# file), so one project's vita.py sees another's run. Builds stay per project.
SHARED_DEVICE_LOCK = Path(os.environ.get('VITA_DEVICE_LOCK') or Path.home() / '.t3' / 'vita-device.lock')


def path(name):
    if name not in LOCKS and not INSTANCE_LOCK.fullmatch(name or ''):
        sys.exit(f'unknown lock {name!r}; one of {", ".join(LOCKS)} or vita3k-<n>')
    if name == 'vita-device':
        return SHARED_DEVICE_LOCK
    return WORK / f'{name}.lock'


def text_of(name):
    """The lock file's text, or None when it is free. UTF-8, as take writes it (the locale's code page
    before 21 Oct: a holder with a non-ASCII name never matched in release). PermissionError: a lock
    file being deleted (clear_stale) can't be opened for that moment."""
    try:
        return path(name).read_text(encoding='utf-8', errors='replace')
    except (FileNotFoundError, PermissionError):
        return None


def first_line(text):
    lines = (text or '').strip().splitlines()
    return lines[0] if lines else None


def holder_of(name):
    """The lock's first line ("<holder: purpose> HH:MM"), or None when it is free."""
    return first_line(text_of(name))


def pid_line(text):
    found = re.search(r'^pid (\d+) (\d+)$', text or '', re.MULTILINE)
    return (int(found[1]), int(found[2])) if found else None


def process_of(name):
    """(pid, start time) of the lock.py process holding the lock with run (its second line), or None."""
    return pid_line(text_of(name))


def process_start(pid):
    """A running process's start time (a Windows FILETIME), or None when no process has that pid."""
    kernel32 = winapi.kernel32
    kernel32.WaitForSingleObject.argtypes = [ctypes.c_void_p, ctypes.c_uint32]
    kernel32.WaitForSingleObject.restype = ctypes.c_uint32
    kernel32.GetProcessTimes.argtypes = [ctypes.c_void_p, *[ctypes.c_void_p] * 4]
    kernel32.CloseHandle.argtypes = [ctypes.c_void_p]
    handle = kernel32.OpenProcess(0x101000, False, pid)  # SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION
    if not handle:
        if ctypes.get_last_error() == 87:  # ERROR_INVALID_PARAMETER: no process with this PID
            return None
        raise ctypes.WinError(ctypes.get_last_error())
    try:
        state = kernel32.WaitForSingleObject(handle, 0)
        if state == 0:  # the process has exited
            return None
        if state != 258:  # WAIT_TIMEOUT: still alive
            raise ctypes.WinError(ctypes.get_last_error())
        times = [ctypes.c_ulonglong() for _ in range(4)]
        if not kernel32.GetProcessTimes(handle, *(ctypes.byref(t) for t in times)):
            raise ctypes.WinError(ctypes.get_last_error())
        return times[0].value
    finally:
        kernel32.CloseHandle(handle)


def stale_text(text):
    """Whether a lock's text names a run whose lock.py process has ended (killed before it could
    release the lock). Its command ended with it (run's job)."""
    holder = pid_line(text)
    if holder is None:
        return False
    try:
        return process_start(holder[0]) != holder[1]
    except OSError:
        return False  # a process we cannot query may still hold the lock


def user_holder(text):
    holder = first_line(text) or ''
    return re.match(r'user\b', holder, re.I) is not None or 'USER' in holder


def may_clear(name, text):
    return (name != 'vita-device' or not user_holder(text)) and stale_text(text)


def stale(name):
    return may_clear(name, text_of(name))


GENERIC_READ, DELETE = 0x80000000, 0x00010000
SHARE_ALL = 0x7  # FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE
SHARE_READ_DELETE = 0x5
OPEN_EXISTING = 3
FILE_DISPOSITION_INFO = 4  # FileDispositionInfo
INVALID_HANDLE = ctypes.c_void_p(-1).value


def clear_stale(name):
    """Remove the lock if it is stale. Only the file that was judged stale goes (delete_if). Before
    (21 Oct) it was read, then unlinked by name: two waiters could both find the same stale lock, the
    first remove it and take the lock, and the second then remove that new lock and take it too."""
    text, outcome = delete_if(name, lambda text: may_clear(name, text))
    if outcome == 'deleted':
        print(f'{name}: removed the lock of {first_line(text)}, whose lock.py process has ended', flush=True)


def delete_if(name, judge):
    """Delete the lock if judge(its text) says so, judging and deleting the same file: it is opened,
    read and judged through one handle, and deleted through a second one ReOpenFile makes from it (the
    same file, whatever the name has become meanwhile). The first handle shares everything, so a
    reader (holder_of) never fails on it; the second is refused while another job reads the file (it
    opens it without delete sharing). The text read (None for none) and what became of the file:
    'free', 'kept', 'deleted' or 'busy' (refused)."""
    kernel32 = winapi.kernel32
    kernel32.CreateFileW.restype = ctypes.c_void_p
    uint, pointer = ctypes.c_uint32, ctypes.c_void_p
    kernel32.CreateFileW.argtypes = [ctypes.c_wchar_p, uint, uint, pointer, uint, uint, pointer]
    kernel32.ReOpenFile.restype = pointer
    kernel32.ReOpenFile.argtypes = [pointer, uint, uint, uint]
    kernel32.ReadFile.argtypes = [pointer, pointer, uint, pointer, pointer]
    kernel32.SetFileInformationByHandle.argtypes = [pointer, ctypes.c_int, pointer, uint]
    kernel32.CloseHandle.argtypes = [pointer]
    handle = kernel32.CreateFileW(str(path(name)), GENERIC_READ, SHARE_ALL, None, OPEN_EXISTING, 0, None)
    if handle in (None, INVALID_HANDLE):
        return None, 'free' if ctypes.get_last_error() in (2, 3) else 'busy'
    try:
        buffer, size = ctypes.create_string_buffer(4096), ctypes.c_ulong()
        parts = []
        while True:
            if not kernel32.ReadFile(handle, buffer, len(buffer), ctypes.byref(size), None):
                return None, 'busy'
            if not size.value:
                break
            parts.append(buffer.raw[: size.value])
        text = b''.join(parts).decode('utf-8', errors='replace').replace('\r\n', '\n')  # as read_text
        if not judge(text):
            return text, 'kept'
        deleting = kernel32.ReOpenFile(handle, GENERIC_READ | DELETE, SHARE_READ_DELETE, 0)
        if deleting in (None, INVALID_HANDLE):
            return text, 'busy'
        try:
            delete = ctypes.c_ubyte(1)  # FILE_DISPOSITION_INFO.DeleteFile: the file goes when the handles close
            if not kernel32.SetFileInformationByHandle(deleting, FILE_DISPOSITION_INFO, ctypes.byref(delete), 1):
                return text, 'busy'
            return text, 'deleted'
        finally:
            kernel32.CloseHandle(deleting)
    finally:
        kernel32.CloseHandle(handle)


def remove(lock):
    """Delete our own lock file. Windows refuses while another job reads it (holder_of, for a moment):
    try again for a second or two."""
    for attempt in range(40):
        try:
            lock.unlink(missing_ok=True)
        except PermissionError:
            if attempt == 39:
                raise
            time.sleep(0.05)
        else:
            return


def other_build_locks(name):
    """The locks that must be free for name to count as taken: the other build lock of a build lock."""
    return [other for other in BUILD_LOCKS if other != name] if name in BUILD_LOCKS else []


READER = 'reader'  # the lock file's line of a reader's lock (take's reader)


def building(name):
    """Whether name is held by anything but a reader: the other build lock as take and wait see it. A
    file just created and not written yet, or being deleted, counts as held (the next poll looks again)."""
    return path(name).exists() and not re.search(rf'^{READER}$', text_of(name) or '', re.MULTILINE)


def holding(name):
    """Who holds the lock, since when and for how long ("<holder: purpose> HH:MM (N min)"), or "free"."""
    text = holder_of(name)
    try:
        minutes = f' ({(time.time() - path(name).stat().st_mtime) / 60:.0f} min)'
    except FileNotFoundError:
        minutes = ''
    return f'{text}{minutes}' if text else 'free'


def held_by(name):
    return f'{name} held by: {holding(name)}'


@contextmanager
def admission(name, wait, reader, end):
    """Register once, so a later conflicting taker cannot jump ahead between polls."""
    lock = path(name)
    domain = path('vita-build') if name in BUILD_LOCKS else lock
    queue = domain.with_suffix(domain.suffix + '.queue')
    queue.mkdir(exist_ok=True)
    ticket = None
    try:
        while ticket is None:
            # Serialize registration and checking. Windows releases this byte lock on process exit.
            with (queue / 'admission').open('a+b') as gate:
                gate.seek(0)
                try:
                    msvcrt.locking(gate.fileno(), msvcrt.LK_NBLCK, 1)
                except OSError as error:
                    if error.errno != 13:
                        raise
                else:
                    try:
                        stamp = time.monotonic_ns()
                        if wait > 0:
                            start = process_start(os.getpid())
                            ticket = queue / f'{stamp:020d}-{os.getpid()}-{start}-{int(reader)}-{name}.wait'
                            ticket.touch(exist_ok=False)
                        else:
                            stamp = None
                            ticket = False
                        earlier = queued_ahead(queue, stamp, name, reader)
                    finally:
                        gate.seek(0)
                        msvcrt.locking(gate.fileno(), msvcrt.LK_UNLCK, 1)
                    break
            if time.monotonic() >= end:
                yield False, queue, True
                return
            time.sleep(min(0.05, max(0, end - time.monotonic())))
        yield ticket, queue, earlier
    finally:
        if ticket:
            ticket.unlink(missing_ok=True)


def queued_ahead(queue, stamp, name, reader):
    for entry in sorted(queue.glob('*.wait')):
        when, pid, start, reading, other = entry.stem.split('-', 4)
        if stamp is not None and int(when) >= stamp:
            break
        if other != name and (reader or reading == '1'):
            continue
        if stale_text(f'pid {pid} {start}'):
            entry.unlink(missing_ok=True)
        elif entry.exists():
            return True
    return False


def publish(lock, text):
    """Publish complete contents at once. On Windows rename fails if the destination exists."""
    with tempfile.NamedTemporaryFile(dir=lock.parent, delete=False) as file:
        file.write(text.encode('utf-8'))
    pending = Path(file.name)
    try:
        pending.rename(lock)
    finally:
        pending.unlink(missing_ok=True)


def take(name, holder, wait, process=False, reader=False):
    """process: name this process in the lock (run), so a lock it can no longer release counts as free.
    reader: a job that only reads what the build lock guards (vita.py's sync of the PS Vita build): it
    doesn't wait for the other build lock, and the other doesn't wait for it (building)."""
    lock = path(name)
    lock.parent.mkdir(parents=True, exist_ok=True)  # work/ doesn't exist before a checkout's first build
    others = [] if reader else other_build_locks(name)
    if not math.isfinite(wait) or wait < 0:
        sys.exit('--wait must be a finite, non-negative number')
    if not owner(holder) or len(holder.splitlines()) != 1 or not holder.isprintable():
        sys.exit('holder must be one printable line with a name')
    end = time.monotonic() + wait
    own = f'pid {os.getpid()} {process_start(os.getpid())}\n' if process else ''
    own += f'{READER}\n' if reader else ''
    waiting = False
    with admission(name, wait, reader, end) as (ticket, queue, queued):
        while True:
            if not queued:
                for other in [name, *others]:
                    clear_stale(other)
                busy = next((other for other in others if building(other)), None)
                if busy is None:
                    try:
                        publish(lock, f'{holder} {time.strftime("%H:%M")}\n{own}')
                    except (FileExistsError, PermissionError):  # old lock exists or is being deleted
                        busy = name
                    else:
                        busy = next((other for other in others if building(other)), None)
                        if busy is None:
                            return 0
                        remove(lock)  # an older lock.py took the other build lock between the checks
            message = 'earlier waiter' if queued else held_by(busy)
            remaining = end - time.monotonic()
            if remaining <= 0:
                print(f'{name}: {message}', flush=True)
                return NOT_TAKEN
            if not waiting:
                waiting = True
                print(f'{message}; waiting up to {wait:.0f} s for {name}', flush=True)
            time.sleep(min(POLL_SECONDS, remaining))
            if not ticket:
                return NOT_TAKEN
            queued = queued_ahead(queue, int(ticket.name.split('-', 1)[0]), name, reader)


def wait_free(name, wait):
    """Wait until name could be taken (it and, for a build lock, the other one free) without taking
    it: 0, or NOT_TAKEN after wait seconds. Another job may take it before the caller does. A reader
    holding the other build lock doesn't count (take's reader), one holding name does."""
    if not math.isfinite(wait) or wait < 0:
        sys.exit('--wait must be a finite, non-negative number')
    end = time.monotonic() + wait
    others = other_build_locks(name)
    waiting = False
    while True:
        for other in [name, *others]:
            clear_stale(other)
        busy = name if path(name).exists() else next((other for other in others if building(other)), None)
        if busy is None:
            return 0
        if time.monotonic() >= end:
            print(held_by(busy), flush=True)
            return NOT_TAKEN
        if not waiting:
            waiting = True
            print(f'{held_by(busy)}; waiting up to {wait:.0f} s', flush=True)
        time.sleep(max(0.0, min(POLL_SECONDS, end - time.monotonic())))


def owner(text):
    """The name before the purpose in a holder ("me: purpose") or a lock's text ("me: purpose 16:09")."""
    return re.sub(r' \d{1,2}:\d\d$', '', text.strip()).split(':')[0].strip()


def release(name, holder):
    """Remove the lock if the holder's name is its owner's. The lock judged is the lock removed
    (delete_if): read, then unlinked by name, a second release of the same lock running at the same
    time would have removed the lock another job took in between."""
    # The whole name must match: "a" must not release "ab: ..." (or "" anyone's lock).
    def ours_to_release(text):
        held = first_line(text)
        process = pid_line(text)
        return (held is not None and bool(owner(holder)) and owner(held) == owner(holder)
                and (
                    process is None
                    or (process[0] == os.getpid() and process[1] == process_start(os.getpid()))
                    or (name == 'vita-device' and user_holder(text) and stale_text(text))
                ))

    for attempt in range(40):
        text, outcome = delete_if(name, ours_to_release)
        if outcome in ('free', 'deleted'):
            return 0
        if outcome == 'kept':
            if first_line(text) is None:
                return 0  # an empty file: being written by take, nobody's yet (as when free)
            print(f'{name} is held by someone else: {first_line(text)}')
            return 1
        time.sleep(0.05)  # another job is reading it (holder_of), for a moment
    sys.exit(f'{name}: could not remove the lock, another job keeps it open')


def held_here():
    """The locks the runs this process is in hold: RUB_LOCKS, which each run extends (`lock.py run
    vita-build -- ... lock.py run vita-device -- vita.py sync` holds both)."""
    return [name for name in dict.fromkeys(os.environ.get('RUB_LOCKS', '').split(',')) if name]


def ours(name):
    """Whether this process may act as the lock's holder: a run it is in holds it (held_here), or
    RUB_HOLDER names the holder of a lock taken with take."""
    text = text_of(name)
    if name in held_here():
        if name == 'vita-device' and user_holder(text):
            receipt = pid_line('pid ' + os.environ.get('RUB_DEVICE_LOCK_PID', ''))
            return receipt is not None and receipt == pid_line(text) and not stale_text(text)
        return True
    mine = os.environ.get('RUB_HOLDER', '')
    held = first_line(text)
    return bool(held and mine and pid_line(text) is None and owner(mine) == owner(held))


def run(name, holder, wait, command):
    if not command:
        sys.exit('run: no command after --')
    join_job_ending_with_this_process()
    if take(name, holder, wait, process=True) != 0:
        return NOT_TAKEN
    try:
        locks = ','.join(dict.fromkeys([*held_here(), name]))
        env = {**os.environ, 'RUB_LOCK': name, 'RUB_LOCKS': locks}
        if name == 'vita-device':
            env['RUB_DEVICE_LOCK_PID'] = f'{os.getpid()} {process_start(os.getpid())}'
        return run_to_end(command, env)
    finally:
        release(name, holder)


def run_to_end(command, env):
    """Run the command and wait for it, also after Ctrl+C: the console sends Ctrl+C to the command as
    well, which ends it in its own time (subprocess.run would kill it a quarter of a second later, in
    the middle of a console transfer). The command's exit code, or INTERRUPTED after a Ctrl+C."""
    process = subprocess.Popen(command, env=env)
    interrupted = False
    while True:
        try:
            code = process.wait()
        except KeyboardInterrupt:
            interrupted = True
            print('lock.py: waiting for the command to end (Ctrl+Break stops both at once)', flush=True)
        else:
            return INTERRUPTED if interrupted else code


def join_job_ending_with_this_process():
    """Put this process in a Windows job that kills its processes when its last handle closes. The
    only handle is this process's, never closed, so whatever the command starts (the pipeline, the
    Unity editor it runs) ends when lock.py ends, however that happens: a killed lock.py would leave
    its Unity editor building."""
    kernel32 = winapi.kernel32
    try:
        job = winapi.kill_on_close_job()
        winapi.check(kernel32.AssignProcessToJobObject(job, kernel32.GetCurrentProcess()), 'AssignProcessToJobObject')
    except OSError as error:
        sys.exit(f'lock.py: cannot supervise the command in a Windows job ({error})')


def main(argv):
    sys.stdout.reconfigure(errors='replace')  # a holder's name the console's code page lacks
    command = argv[argv.index('--') + 1 :] if '--' in argv else []
    argv = argv[: argv.index('--')] if '--' in argv else argv
    parser = argparse.ArgumentParser(
        prog='lock.py', description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter
    )
    parser.add_argument('action', choices=['take', 'release', 'run', 'wait', 'status'])
    parser.add_argument('name', nargs='?', help=f'{", ".join(LOCKS)} or vita3k-<n>')
    parser.add_argument('holder', nargs='?', help='"<name>: <purpose>"; release needs only the name')
    parser.add_argument(
        '--wait',
        dest='wait',
        type=float,
        default=0,
        metavar='SECONDS',
        help='take, run, wait: how long to wait for the lock (default 0: fail at once)',
    )
    args = parser.parse_args(argv)
    if args.action == 'status':
        instances = sorted((p.stem for p in WORK.glob('vita3k-*.lock') if INSTANCE_LOCK.fullmatch(p.stem)),
                           key=lambda n: int(n.split('-')[1]))
        for name in (*LOCKS, *instances):
            note = ' (stale: its lock.py has ended; the next take removes it)' if stale(name) else ''
            print(f'{name:12} {holding(name)}{note}')
        return 0
    if args.action == 'wait':
        if args.name is None:
            parser.error('wait needs a lock name')
        return wait_free(args.name, args.wait)
    if args.name is not None:
        path(args.name)  # an unknown name exits here
    if args.name is None or args.holder is None:
        parser.error(f'{args.action} needs a lock name and a holder')
    if args.action == 'take':
        return take(args.name, args.holder, args.wait)
    if args.action == 'release':
        return release(args.name, args.holder)
    return run(args.name, args.holder, args.wait, command)


if __name__ == '__main__':
    sys.exit(main(sys.argv[1:]))
