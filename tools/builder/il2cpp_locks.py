"""Cheaper locks in the PS Vita's IL2CPP runtime (RUB_FAST_LOCKS=1; off by default): libil2cpp source patches.

il2cpp.exe compiles libil2cpp from the editor's sources into the code module (work/builder/il2cpp/cache/libil2cpp;
the plugin's prebuilt libil2cpp_r.a is never linked: the link map has no member of it), so the runtime can be
patched at the source, as il2cpp.py's RubNullReference patch does, and the patch is inert without its define.

Why (work/cpu, disassembly of the module and of PSP2Player/Media/Modules/pthread.suprx): Unity's pthread layer for the
PS Vita is slow. pthread_self() calls sceKernelGetThreadId and sceKernelGetThreadInfo (a 0x80-byte copy) and parses the
thread id from the thread's name; pthread_mutex_lock waits on a kernel semaphore and pthread_mutex_unlock calls
pthread_self, signals it and may change the thread's priority twice; pthread_rwlock_rdlock/unlock wait on and signal a
kernel semaphore. libil2cpp reaches them on its hottest paths:
- every C# lock: Monitor::TryEnter and Monitor::Exit read os::Thread::CurrentThreadId() (pthread_self) once each, and
  Exit, which deflates the monitor of every uncontended lock, resets an os::Event (pthread mutex lock + unlock) even when
  no thread waits: about 9 kernel calls per lock, the 50 us RUB_BENCH measured (Windows: 30 ns).
- every typeof(T) and so every GetComponent<T>(): Reflection::GetTypeObject takes s_ReflectionICallsLock, an
  os::ReaderWriterLock over pthread_rwlock (2 kernel calls a lookup).
The patches, each under #if defined(RUB_FAST_LOCKS):
- os/Posix/ThreadImpl.cpp: CurrentThreadId keeps each thread's pthread_self() value in a __thread variable (the same
  value as before, read once per thread; the PS Vita layer's own ThreadLocalValueImpl uses __thread).
- vm/Monitor.cpp: Exit resets flushAcknowledged and runs the kick-off loop only when a thread waits on the monitor
  (the loop was already skipped then; the reset only fed the 1 ms waits of that loop, which re-checks its count).
- os/ReaderWriterLock.cpp: on the PS Vita, the generic ReaderWriterLockImpl (one os::FastMutex: the PS Vita's
  sceKernelLwMutex, recursive, which locks without a kernel call when uncontended) instead of pthread_rwlock.
  Readers no longer run side by side; the only users are vm::Reflection's object caches, short lookups.
"""

import os
from pathlib import Path

import paths

DEFINE = 'RUB_FAST_LOCKS'
LIBIL2CPP = paths.EDITOR_DATA / 'il2cpp' / 'libil2cpp'

_THREAD_OLD = """    uint64_t ThreadImpl::CurrentThreadId()
    {
        return posix::PosixThreadIdToThreadId(pthread_self());
    }
"""
_THREAD_NEW = f"""#if defined({DEFINE})
    // RubVita (tools/builder/il2cpp_locks.py): the PS Vita's pthread_self makes two kernel calls; the id doesn't change.
    struct RubThreadId
    {{
        uint64_t id;
        int set;
    }};
    static __thread RubThreadId s_RubThreadId;
#endif

    uint64_t ThreadImpl::CurrentThreadId()
    {{
#if defined({DEFINE})
        RubThreadId* cached = &s_RubThreadId;  // one __tls_get_addr (SceLibc)
        if (!cached->set)
        {{
            cached->id = posix::PosixThreadIdToThreadId(pthread_self());
            cached->set = 1;
        }}
        return cached->id;
#else
        return posix::PosixThreadIdToThreadId(pthread_self());
#endif
    }}
"""

_MONITOR_OLD = """            monitor->flushAcknowledged.Reset();
            while (os::Atomic::Add(&monitor->numThreadsWaitingForSemaphore, 0) != 0)
            {
                monitor->semaphore.Post(monitor->numThreadsWaitingForSemaphore);
                // If a thread starts waiting right after we have read numThreadsWaitingForSemaphore,
                // we won't release the semaphore enough times. So don't wait spend a long time waiting
                // for acknowledgement here.
                monitor->flushAcknowledged.Wait(1, false);
            }
"""
_MONITOR_NEW = f"""#if defined({DEFINE})
            // RubVita (tools/builder/il2cpp_locks.py): no event reset (a pthread mutex on the PS Vita) when no one waits.
            if (os::Atomic::Add(&monitor->numThreadsWaitingForSemaphore, 0) != 0)
#endif
            {{
            monitor->flushAcknowledged.Reset();
            while (os::Atomic::Add(&monitor->numThreadsWaitingForSemaphore, 0) != 0)
            {{
                monitor->semaphore.Post(monitor->numThreadsWaitingForSemaphore);
                // If a thread starts waiting right after we have read numThreadsWaitingForSemaphore,
                // we won't release the semaphore enough times. So don't wait spend a long time waiting
                // for acknowledgement here.
                monitor->flushAcknowledged.Wait(1, false);
            }}
            }}
"""

_RWLOCK_OLD = """#elif IL2CPP_THREADS_PTHREAD
#include "os/Posix/ReaderWriterLockImpl.h"
"""
_RWLOCK_NEW = f"""#elif IL2CPP_THREADS_PTHREAD && !(IL2CPP_TARGET_PSP2 && defined({DEFINE}))
// RubVita (tools/builder/il2cpp_locks.py): with {DEFINE} the PS Vita takes the generic one below (a FastMutex).
#include "os/Posix/ReaderWriterLockImpl.h"
"""

PATCHES = [
    ('os/Posix/ThreadImpl.cpp', _THREAD_OLD, _THREAD_NEW),
    ('vm/Monitor.cpp', _MONITOR_OLD, _MONITOR_NEW),
    ('os/ReaderWriterLock.cpp', _RWLOCK_OLD, _RWLOCK_NEW),
]


def enabled():
    value = os.environ.get(DEFINE, '0').strip() or '0'
    if value not in ('0', '1'):
        raise SystemExit(f'{DEFINE}={value}: takes 0 or 1 (tools/builder/il2cpp_locks.py)')
    return value == '1'


def compiler_flags():
    """What il2cpp.py adds to --compiler-flags (the define reaches libil2cpp's files too)."""
    return f' -D{DEFINE}' if enabled() else ''


def stamp():
    """Goes into il2cpp.py's build stamp, so a change of the patches or of the switch rebuilds the module."""
    return ''.join(new for _, _, new in PATCHES) + f'{DEFINE}={int(enabled())}'


def patched(root: Path = LIBIL2CPP):
    """{relative path: (raw bytes now, patched bytes)} for the files of `root` (CRLF kept)."""
    out = {}
    for rel, old, new in PATCHES:
        raw = (root / rel).read_bytes()
        crlf = b'\r\n' in raw
        text = raw.decode('utf-8').replace('\r\n', '\n')
        if new not in text:
            if text.count(old) != 1:
                raise SystemExit(f'il2cpp_locks: {rel}: the text to patch is not there once (another Unity version?)')
            text = text.replace(old, new)
        data = (text.replace('\n', '\r\n') if crlf else text).encode('utf-8')
        out[rel] = (raw, data)
    return out


def patch(root: Path = LIBIL2CPP):
    """Patch the editor's libil2cpp in place (once; inert without the define). Run only under the vita-build lock."""
    for rel, (raw, data) in patched(root).items():
        if raw != data:
            (root / rel).write_bytes(data)


def write_copies(dest: Path, root: Path = LIBIL2CPP):
    """Patched copies of the files under dest (work/cpu's prototype compile), the editor's tree untouched."""
    for rel, (_, data) in patched(root).items():
        p = dest / rel
        p.parent.mkdir(parents=True, exist_ok=True)
        p.write_bytes(data)
