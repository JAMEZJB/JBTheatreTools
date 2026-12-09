# Settings file lock (`claude.json.lock`)

`claude.json` holds Claude's switch, the suite show lock, each app's own show lock and each app's permissions. Several
programs write it, each in its own process:

- Stagehand;
- every suite app (its own show lock and its own permissions), through the bundled `stagehand` Python module;
- the launcher on macOS and Windows (the suite show lock and an app's own show lock).

Every writer reads the file, changes its part and replaces the file atomically. An atomic replace stops a reader ever
seeing half a file, but on its own it does not stop two writers from losing an edit: if A and B both read, then A
writes and B writes, A's change is gone. The lock below makes those read → modify → replace steps take turns across
processes (and across threads of one process).

## Rules

1. **Every program that writes `claude.json` takes this lock around its read → modify → write → replace.** That
   includes restoring the file from a settings backup and replacing a damaged file at a person's request. Programs that
   only read the file take no lock.
2. **Hold it only for that.** No network, no dialogs, no waiting for a person while holding it.
3. **No lock, no write.** If the lock isn't had within the wait, write nothing and report the write as failed (a
   switch then says it couldn't be saved, with a way to try again). Never write without the lock.
4. **Never delete the lock file.** Don't rename it, replace it or write anything in it either. It is created the first
   time it is needed and then stays. The lock is the operating system's lock on that file, not the file itself.
5. **Never replace an unreadable `claude.json`.** If the file exists but can't be read, isn't JSON, isn't a JSON object
   or its `schema` isn't 1, the write fails and the file is left exactly as it is: writing a fresh file over it would
   drop every app's permissions, every show lock and Claude's switch. Only a missing file starts a fresh one:
   `{"schema": 1, "enabled": false, "showLock": false, "apps": {}}` plus the change.

## Files

| File | What it is |
|---|---|
| `claude.json` | The settings. macOS: `~/Library/Application Support/JBTheatreTools/claude.json`. Windows: `%APPDATA%\JBTheatreTools\claude.json`. |
| `claude.json.lock` | The lock file, in the same folder, owner-only. Empty. Created if missing, never deleted. |

## The lock

The lock is an exclusive, non-blocking operating-system lock on `claude.json.lock`, tried every 20 ms until it is had
or the wait is over. The operating system drops it when the holder closes the file or its process ends, so a writer
that crashes or is killed leaves nothing behind and there is nothing to clean up.

### macOS

- Open: `open(path, O_RDWR | O_CREAT | O_CLOEXEC, 0600)`.
- Lock: `flock(fd, LOCK_EX | LOCK_NB)`; `EWOULDBLOCK` means another writer has it: try again in 20 ms.
- Release: `flock(fd, LOCK_UN)`, then `close(fd)`.
- Python: `fcntl.flock` on the same file is the same lock.

A `flock` lock belongs to the open file, not to the process, so two opens in one process exclude each other too.
Don't use `fcntl(F_SETLK)` or `lockf`: those are a different lock, and they don't separate threads of one process.

### Windows

- Open with read and write access, sharing read, write and delete, so that every writer can open the file to try:
  .NET `new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete)`.
- Lock byte 0, length 1, without waiting (`LockFile`): .NET `stream.Lock(0, 1)`, which throws an `IOException` while
  another writer has it; Python `msvcrt.locking(fd, msvcrt.LK_NBLCK, 1)` after seeking to 0, which raises `OSError`.
  Both lock the same byte range of the same file, so they exclude each other, and two handles in one process do too.
- Release: unlock the same range (`stream.Unlock(0, 1)`; `msvcrt.locking(fd, msvcrt.LK_UNLCK, 1)` at position 0), then
  close.

Don't open the lock file without sharing (`FileShare.None`): the next writer couldn't open it to try.

## Steps

1. Create the folder if it is missing. Open (or create) `claude.json.lock`.
2. Take the lock, trying every 20 ms for up to the wait. Not had in time (or the file can't be opened): close it, write
   nothing, and report the write as failed.
3. Read `claude.json`. Missing: start from the fresh file above. Unreadable: let go of the lock and fail (rule 5).
4. Change your part, and only your part.
5. Write a temporary file in the same folder (owner-only) and replace `claude.json` with it. On Windows a replace can
   be refused for a moment while a reader has the file open: try it again, up to 10 times 50 ms apart. Remove the
   temporary file if the write fails.
6. Let go of the lock and close the file, on every path, including a failed write.

### Timings

| | |
|---|---|
| Retry interval | 20 ms |
| Longest wait | 2 s |
| Longest wait for a write on a UI thread that must not stall (the launchers, when their window comes forward) | about 60 ms |
| Windows replace retries, inside the lock | up to 10, 50 ms apart (at most 0.5 s) |

The longest hold (the replace retries) is well inside the longest wait, so a waiter only times out when something is
really wrong. A program with a window makes the 2 s write off its UI thread: the switch takes effect at once in the
program itself, and the result (saved, or the failure with a Retry) follows.

## Python reference

Copy this into the bundled module and use it for every write of `claude.json`. Keep any in-process
`threading.Lock` as well, and take it first.

```python
"""claude.json.lock: one writer of claude.json at a time, across processes. See docs/settings-file-lock.md."""
from __future__ import annotations

import contextlib
import json
import os
import time

RETRY_EVERY = 0.020    # seconds between tries for the lock
WAIT = 2.0             # longest wait for the lock: after that the write fails, nothing is written
REPLACE_TRIES = 10     # Windows: a replace refused while a reader has the file open is tried again,
REPLACE_EVERY = 0.050  # this far apart (inside the lock: at most 0.5 s)


class LockBusy(OSError):
    """Another writer held claude.json.lock for the whole wait: nothing was written."""


class Unreadable(ValueError):
    """claude.json exists but can't be read: it is never replaced (that would drop every app's settings)."""


if os.name == "nt":
    import msvcrt

    def _try_lock(fd: int) -> bool:
        os.lseek(fd, 0, os.SEEK_SET)
        try:
            msvcrt.locking(fd, msvcrt.LK_NBLCK, 1)  # LockFile on byte 0, as .NET's FileStream.Lock(0, 1)
        except OSError:
            return False                            # another writer has it
        return True

    def _unlock(fd: int) -> None:
        os.lseek(fd, 0, os.SEEK_SET)
        msvcrt.locking(fd, msvcrt.LK_UNLCK, 1)
else:
    import fcntl

    def _try_lock(fd: int) -> bool:
        try:
            fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)  # as the launcher's flock(LOCK_EX | LOCK_NB)
        except BlockingIOError:
            return False                                 # another writer has it
        return True

    def _unlock(fd: int) -> None:
        fcntl.flock(fd, fcntl.LOCK_UN)


@contextlib.contextmanager
def settings_file_lock(path, wait: float = WAIT):
    """Hold <path>.lock around a read -> modify -> write -> replace of <path>. Raises LockBusy when another writer
    holds it for longer than `wait`, or OSError when the lock file can't be opened: write nothing then."""
    lock = os.fspath(path) + ".lock"
    os.makedirs(os.path.dirname(os.path.abspath(lock)), exist_ok=True)
    fd = os.open(lock, os.O_RDWR | os.O_CREAT, 0o600)  # created once, never deleted
    try:
        deadline = time.monotonic() + wait
        while not _try_lock(fd):
            left = deadline - time.monotonic()
            if left <= 0:
                raise LockBusy(f"{lock} was held by another writer for {wait:g} s: not written")
            time.sleep(min(RETRY_EVERY, left))
        try:
            yield
        finally:
            _unlock(fd)
    finally:
        os.close(fd)


def empty() -> dict:
    """A new settings file: disconnected, unlocked."""
    return {"schema": 1, "enabled": False, "showLock": False, "apps": {}}


def load(path) -> dict | None:
    """claude.json, or None when there is none. Raises Unreadable when it exists but can't be read, isn't a JSON
    object or isn't schema 1."""
    try:
        with open(path, "rb") as f:
            raw = f.read()
    except FileNotFoundError:
        return None
    except OSError as e:
        raise Unreadable(f"{path} can't be read ({e})") from e
    try:
        data = json.loads(raw)
    except ValueError as e:
        raise Unreadable(f"{path} isn't JSON ({e})") from e
    if not isinstance(data, dict) or data.get("schema") != 1:
        raise Unreadable(f"{path} isn't a schema 1 settings file")
    return data


def write_private(path, text: str) -> None:
    """A temporary file in the same folder, owner-only, then an atomic replace (tried again on Windows)."""
    path = os.fspath(path)
    tmp = f"{path}.{os.getpid()}.{time.monotonic_ns()}.tmp"
    fd = os.open(tmp, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600)
    try:
        with os.fdopen(fd, "wb") as f:
            f.write(text.encode("utf-8"))
            f.flush()
            os.fsync(f.fileno())
        for attempt in range(REPLACE_TRIES):
            try:
                os.replace(tmp, path)
                return
            except PermissionError:
                if os.name != "nt" or attempt == REPLACE_TRIES - 1:
                    raise
                time.sleep(REPLACE_EVERY)
    finally:
        with contextlib.suppress(FileNotFoundError):
            os.unlink(tmp)


def update(path, change, wait: float = WAIT) -> dict:
    """Read -> change(data) -> write, holding the lock. A missing file starts from empty(); an unreadable one raises
    Unreadable and is left as it is; LockBusy when the lock isn't had within `wait`. Nothing is written on any error."""
    with settings_file_lock(path, wait):
        data = load(path)
        if data is None:
            data = empty()
        change(data)
        write_private(path, json.dumps(data, indent=2))
        return data
```

Use (an app's own show lock):

```python
def set_app_show_lock(app_id: str, on: bool) -> None:
    def change(d):
        app = d.setdefault("apps", {}).setdefault(app_id, {})
        app["showLock"] = bool(on)
    with _write_lock:
        update(settings_file(), change)   # LockBusy / Unreadable: say the switch wasn't saved
```

A caller turns `LockBusy` and `Unreadable` into "couldn't be saved" for the person, as it would any other failed
write. Replacing a damaged file (a person asked for it) is `write_private(settings_file(), json.dumps(empty()))` inside
`settings_file_lock(...)`.

## Where it is implemented

- macOS launcher: `JBTheatreTools/Sources/JBTheatreTools/SettingsFileLock.swift`, used by
  `ClaudeSettingsFile.setSuiteShowLock` and `setAppShowLock` (`ClaudeLink.swift`).
- Windows launcher: `JBTheatreToolsWin/Core/SettingsFileLock.cs`, used by `ClaudeSettingsFile.SetSuiteShowLock` and
  `SetAppShowLock` (`Core/ClaudeLink.cs`). Where tests run it on macOS it takes the same `flock` lock.
- Both launchers' tests run the Python reference above as a second process against their own writer, where a Python
  is available without installing anything.
