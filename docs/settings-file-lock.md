# Settings file lock (`claude.json.lock`)

`claude.json` holds Claude's switch, the suite show lock, each app's own show lock and each app's permissions. Several
programs write it, each in its own process:

- Stagehand;
- every suite app (its own show lock and its own permissions), through the bundled `stagehand` Python module;
- the launcher on macOS and Windows (the suite show lock and an app's own show lock).

Every writer reads the file, changes its part and replaces the file atomically. An atomic replace stops a reader ever
seeing half a file, but on its own it does not stop two writers from losing an edit: if A and B both read, then A
writes and B writes, A's change is gone. The lock below makes those read → modify → replace steps take turns across
processes.

**Rule: every program that writes `claude.json` takes this lock around its read → modify → write → replace.**
That includes restoring the file from a settings backup and putting a damaged file back to a fresh one. Programs that
only read the file take no lock.

## Files

| File | What it is |
|---|---|
| `claude.json` | The settings. macOS: `~/Library/Application Support/JBTheatreTools/claude.json`. Windows: `%APPDATA%\JBTheatreTools\claude.json`. |
| `claude.json.lock` | The lock, in the same folder. Exists only while a writer holds it. |
| `claude.json.lock.stale-<random>` | A stale lock being removed. Exists for a moment only. |

The lock file holds one line, for people reading it while debugging:

```
<pid> <ISO-8601 UTC time> <short writer name>
```

for example `4242 2026-12-09T10:15:30.123Z launcher`. The contents are not parsed, except that a writer compares
them with the line it wrote before deleting the lock (see step 4).

## Steps

1. **Acquire.** Create `claude.json.lock` with an atomic exclusive create, owner-only (0600):
   - macOS / POSIX: `open(path, O_CREAT | O_EXCL | O_WRONLY, 0600)`;
   - .NET: `new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)`;
   - Python: `os.open(path, os.O_CREAT | os.O_EXCL | os.O_WRONLY, 0o600)`.

   Write the line and close the file. Create the folder first if it is missing.
2. **If the lock exists**, look at its modification time.
   - Older than **10 s**: the lock is stale (its writer crashed or was killed). Rename it to
     `claude.json.lock.stale-<random>`, then check the renamed file's age once more. Still stale: delete it. Fresh after
     all (a new lock was made between the age check and the rename): put it back without overwriting anything (a hard
     link, or a move that refuses an existing target) and delete the renamed name. Then go back to step 1 at once. The
     rename is atomic, so when two waiters find the same stale lock only one of them moves it.
   - Otherwise wait **20 ms** and go back to step 1.
   - On Windows a lock that is being deleted can refuse the create with "access denied" for a moment: treat that like
     "the lock exists".
3. **Give up waiting after 2 s.** The operator is never blocked: do the write anyway, without the lock (as before this
   protocol existed), and log a warning that names the lock file and, if it could be read, the line in it. Any other
   error making the lock (a read-only folder, a missing drive) is the same: write without it, and log a warning.
4. **While holding the lock**, and only then: read `claude.json`, change it, write a temporary file in the same folder,
   replace `claude.json` with it. Then **release**: read the lock file and, if it still holds the line this writer
   wrote, delete it. If it holds another line, another writer took it over (this one was judged stale): leave it alone.
   Release on every path, including a failed write, and remove the temporary file on a failed write too.

Hold the lock for as short a time as possible: no network, no dialogs, no waiting for a person while holding it.

### Timings

| | |
|---|---|
| Retry interval | 20 ms |
| Longest wait | 2 s |
| Stale after | 10 s since the lock file's modification time |

A writer on a UI thread that must not stall (the Windows and macOS launchers when their window comes forward) may use
a shorter longest wait, about 60 ms. Everything else uses 2 s.

### Windows

On Windows a replace can be refused for a moment while another process has `claude.json` open for reading. Keep the
short replace-retry loop (up to 40 tries, 50 ms apart) **inside** the lock.

## Python reference

Copy this into the bundled module and use it around every write of `claude.json`. Keep any in-process
`threading.Lock` as well: take it first, then this.

```python
"""claude.json.lock: one writer of claude.json at a time, across processes. See docs/settings-file-lock.md."""
from __future__ import annotations

import contextlib
import logging
import os
import secrets
import time
from datetime import datetime, timezone

RETRY_EVERY = 0.020   # seconds between tries
WAIT = 2.0            # longest wait before writing without the lock
STALE_AFTER = 10.0    # a lock older than this (mtime) is stale

log = logging.getLogger("settings_file_lock")


def _age(path: str) -> float:
    return time.time() - os.stat(path).st_mtime


def _read(path: str) -> str:
    try:
        with open(path, encoding="utf-8") as f:
            return f.read()
    except OSError:
        return ""


def _break_stale(lock: str) -> None:
    stale = f"{lock}.stale-{secrets.token_hex(4)}"
    try:
        os.rename(lock, stale)          # atomic: of two waiters only one moves it
    except OSError:
        return                          # someone else broke it, or it was let go
    try:
        if _age(stale) <= STALE_AFTER:
            # A new lock was made between the age check and the rename: put it back, never over a newer one.
            with contextlib.suppress(OSError):
                os.link(stale, lock)
        else:
            log.warning("removed a stale %s (%s)", lock, _read(stale).strip() or "unknown writer")
    finally:
        with contextlib.suppress(OSError):
            os.unlink(stale)


def _acquire(lock: str, line: str, wait: float) -> bool:
    with contextlib.suppress(OSError):
        os.makedirs(os.path.dirname(lock), exist_ok=True)
    started = time.monotonic()
    while True:
        try:
            fd = os.open(lock, os.O_CREAT | os.O_EXCL | os.O_WRONLY, 0o600)
        except FileExistsError:
            pass
        except PermissionError as e:
            if os.name != "nt":         # on Windows a lock being deleted refuses for a moment
                log.warning("couldn't make %s (%s): writing without the lock", lock, e)
                return False
        except OSError as e:
            log.warning("couldn't make %s (%s): writing without the lock", lock, e)
            return False
        else:
            try:
                os.write(fd, line.encode("utf-8"))
            finally:
                os.close(fd)
            return True
        again = False
        try:
            if _age(lock) > STALE_AFTER:
                _break_stale(lock)
                again = True
        except FileNotFoundError:
            again = True                # let go a moment ago
        except OSError:
            pass
        waited = time.monotonic() - started
        if waited >= wait:
            log.warning("%s was held for %d ms (by %s): writing without the lock",
                        lock, waited * 1000, _read(lock).strip() or "an unknown writer")
            return False
        if not again:
            time.sleep(RETRY_EVERY)


def _release(lock: str, line: str) -> None:
    found = _read(lock)
    if found == line:
        with contextlib.suppress(OSError):
            os.unlink(lock)
    elif found:
        log.warning("%s was taken over by another writer while this one held it", lock)
    else:
        log.warning("%s was already gone when this write let go of it", lock)


@contextlib.contextmanager
def settings_file_lock(path, writer: str, wait: float = WAIT):
    """Hold <path>.lock around a read -> modify -> write -> replace of <path>. Never blocks the caller for longer
    than `wait`: after that the body runs without the lock (a warning is logged). Yields True when the lock is held."""
    lock = os.fspath(path) + ".lock"
    now = datetime.now(timezone.utc).isoformat(timespec="milliseconds").replace("+00:00", "Z")
    line = f"{os.getpid()} {now} {writer}\n"
    held = _acquire(lock, line, wait)
    try:
        yield held
    finally:
        if held:
            _release(lock, line)
```

Use:

```python
with _write_lock, settings_file_lock(settings_file(), "stagehand"):
    data = _load() or empty()
    change(data)
    write_private(settings_file(), json.dumps(data, indent=2))
```

## Where it is implemented

- macOS launcher: `JBTheatreTools/Sources/JBTheatreTools/SettingsFileLock.swift`, used by
  `ClaudeSettingsFile.setSuiteShowLock` and `setAppShowLock`.
- Windows launcher: `JBTheatreToolsWin/Core/SettingsFileLock.cs`, used by `ClaudeSettingsFile.SetSuiteShowLock` and
  `SetAppShowLock`.
- The macOS launcher's tests run the Python reference above, as a second process, against the Swift writer.
