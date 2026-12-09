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
5. **Never replace an unreadable `claude.json` by yourself.** If the file exists but can't be read, isn't JSON, isn't a
   JSON object or its `schema` isn't exactly the integer 1 (see [Reading](#reading-claudejson)), the write fails and the
   file is left exactly as it is: writing a fresh file over it would drop every app's permissions, every show lock and
   Claude's switch. Only a missing file starts a fresh one: `{"schema": 1, "enabled": false, "showLock": false,
   "apps": {}}` plus the change. The one exception is a person asking for it: see
   [Replacing a damaged file](#replacing-a-damaged-file).

## Reading `claude.json`

Every reader (Stagehand, every app, both launchers) reads the file the same way:

- **Schema 1 is exactly the integer 1.** `1` is schema 1; `1.0`, `1.5`, `1e0`, `true` and `"1"` are not. Python:
  `type(x) is int and x == 1` (`bool` is a subclass of `int`, and `1.0 == 1`, so `x == 1` alone is wrong). Swift: an
  integer `NSNumber` (not a `CFBoolean`, not a double, not an `NSDecimalNumber`) equal to 1. .NET: a JSON number
  written without `.`, `e` or `E` whose value is 1.
- **Missing:** nobody has turned anything on (every switch creates the file): Claude is off, show lock is off.
- **Damaged** (it exists but can't be read, isn't JSON, isn't a JSON object or isn't schema 1): **fail closed.** Claude
  counts as not connected (everything Claude asks for is refused), and **show lock counts as on** for every app,
  including an app's own equipment sends that don't go through Claude (Stagehand's `show_lock_state` says `"unknown"`
  and `is_show_locked(strict=True)` treats that as locked). A launcher can't share its show lock while the file is
  damaged: its lock banner says "Claude's settings file is damaged, so show lock can't be shared with apps." and offers
  to replace the file. A launcher's unlock that is still waiting to be written keeps waiting (and keeps saying so)
  until the file can be read again or is replaced, because the apps still take the damaged file as locked.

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

- Open: `open(path, O_RDWR | O_CREAT | O_CLOEXEC | O_NOFOLLOW, 0600)`. `O_NOFOLLOW`: a link put where the lock file
  should be is refused (`ELOOP`), never followed to create or lock a file somewhere else.
- Lock: `flock(fd, LOCK_EX | LOCK_NB)`; `EWOULDBLOCK` means another writer has it: try again in 20 ms.
- Release: `flock(fd, LOCK_UN)`, then `close(fd)`.
- Python: `fcntl.flock` on the same file is the same lock.

A `flock` lock belongs to the open file, not to the process, so two opens in one process exclude each other too.
Don't use `fcntl(F_SETLK)` or `lockf`: those are a different lock, and they don't separate threads of one process.

### Windows

- Open with read and write access, sharing at least read and write, so that every writer can open the file to try:
  .NET `new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete)`
  shares delete as well; Python's `os.open` shares read and write only (the C runtime can't share delete). The two
  work together because no writer asks for delete access: the lock file is never deleted or renamed (rule 4).
- Windows has no `O_NOFOLLOW`: .NET and Python check the path just before opening it and refuse a link (a symlink or
  junction) there, as macOS does.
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
5. Write a new temporary file in the same folder (owner-only; on Windows in binary mode, `O_BINARY`, so nothing
   translates the newlines), flush it to disk (`fsync`; .NET `Flush(flushToDisk: true)`, which is `FlushFileBuffers`)
   and only then replace `claude.json` with it, so a power cut leaves the old copy or the whole new one, never an empty
   file. On Windows a replace can be refused for a moment while a reader has the file open: try it again, up to 10
   times 50 ms apart. Remove the temporary file if the write fails.
6. Let go of the lock and close the file, on every path, including a failed write.

### Timings

| | |
|---|---|
| Retry interval | 20 ms |
| Longest wait | 2 s |
| Longest wait for a write on a UI thread that must not stall (the launchers, when their window comes forward) | about 60 ms |
| Windows replace retries, inside the lock | up to 10, 50 ms apart (at most 0.5 s) |

The longest hold (the replace retries, 9 waits of 50 ms) is well inside the longest wait, so a waiter only times out
when something is really wrong. A program with a window makes the 2 s write off its UI thread: the switch takes effect at once in the
program itself, and the result (saved, or the failure with a Retry) follows.

## Replacing a damaged file

Only when a person asks for it (never by itself), after a confirmation that says what is lost. The launchers offer
it from the lock banner ("Replace Damaged File") while a show lock write waits on a damaged file; Stagehand offers its
own. Every program does exactly this:

1. Take the lock (the normal wait, 2 s).
2. Read `claude.json` again. If it can be read now, or is missing, replace nothing: let go, and write the change as
   usual (a missing file starts fresh).
3. Rename the damaged file, in the same folder, to `claude.json.damaged-<UTC time>`, the time as
   `yyyyMMddTHHmmssZ` (for example `claude.json.damaged-20261209T155221Z`); if that name is taken, add `-2`, `-3` and
   so on. Never over an existing file, and **never delete the damaged copy**: it is the only record of what was set.
   On Windows a rename refused while a reader has the file open is tried again as a replace is (up to 10 times 50 ms
   apart).
4. Write a fresh schema 1 file as in step 5 above: `{"schema": 1, "enabled": false, "showLock": <value>, "apps": {}}`.
   Claude stays switched **off** until the person turns it on in Stagehand. `showLock` is the replacing program's own
   show lock (a launcher writes its own; a program without one writes `true`, which is what every reader took the
   damaged file to mean, unless the person chose otherwise in the same step). No app entries: every app's Claude
   permissions and its own show lock go back to their defaults.
5. If the fresh file can't be written, rename the damaged copy back to `claude.json`, so nothing has changed.
6. Let go of the lock. Tell the person that the apps' permissions are back to their defaults, that Claude is off, and
   that the damaged copy is kept beside the new file, by name.

## Python reference

Copy this into the bundled module and use it for every write of `claude.json`. Keep any in-process
`threading.Lock` as well, and take it first.

```python
"""claude.json.lock: one writer of claude.json at a time, across processes. See docs/settings-file-lock.md."""
from __future__ import annotations

import contextlib
import datetime
import json
import os
import time

RETRY_EVERY = 0.020    # seconds between tries for the lock
WAIT = 2.0             # longest wait for the lock: after that the write fails, nothing is written
REPLACE_TRIES = 10     # Windows: a replace refused while a reader has the file open is tried again,
REPLACE_EVERY = 0.050  # this far apart (inside the lock: at most 0.5 s)
_NOFOLLOW = getattr(os, "O_NOFOLLOW", 0)  # a link where the lock file should be is refused, never followed
_BINARY = getattr(os, "O_BINARY", 0)      # Windows: no newline translation in the files this module writes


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
    if os.name == "nt" and os.path.islink(lock):   # Windows has no O_NOFOLLOW: refuse a link, as .NET does
        raise OSError(f"{lock} is a link: never followed")
    # Shares read and write (os.open can't share delete on Windows; nobody asks for delete access). Created once,
    # never deleted.
    fd = os.open(lock, os.O_RDWR | os.O_CREAT | _NOFOLLOW | _BINARY, 0o600)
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


def is_schema_one(value) -> bool:
    """Exactly the integer 1: not 1.0, 1.5, True or "1" (bool is an int subclass, and 1.0 == 1)."""
    return type(value) is int and value == 1


def load(path) -> dict | None:
    """claude.json, or None when there is none. Raises Unreadable when it exists but can't be read, isn't a JSON
    object or isn't schema 1. A reader that gets Unreadable fails closed: Claude not connected, show lock on."""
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
    if not isinstance(data, dict) or not is_schema_one(data.get("schema")):
        raise Unreadable(f"{path} isn't a schema 1 settings file")
    return data


def write_private(path, text: str) -> None:
    """A new temporary file in the same folder, owner-only, flushed to disk, then an atomic replace (tried again on
    Windows)."""
    path = os.fspath(path)
    tmp = f"{path}.{os.getpid()}.{time.monotonic_ns()}.tmp"
    fd = os.open(tmp, os.O_WRONLY | os.O_CREAT | os.O_EXCL | _BINARY, 0o600)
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


def damaged_name(path, now: datetime.datetime | None = None) -> str:
    """claude.json.damaged-<UTC time>, e.g. claude.json.damaged-20261209T155221Z."""
    now = now or datetime.datetime.now(datetime.timezone.utc)
    return f"{os.path.basename(os.fspath(path))}.damaged-{now.astimezone(datetime.timezone.utc):%Y%m%dT%H%M%SZ}"


def _move_aside(src: str, dst: str) -> None:
    for attempt in range(REPLACE_TRIES):
        try:
            os.rename(src, dst)   # dst is checked to be free first (under the lock nobody else makes these names)
            return
        except PermissionError:
            if os.name != "nt" or attempt == REPLACE_TRIES - 1:
                raise
            time.sleep(REPLACE_EVERY)


def replace_damaged(path, show_lock: bool, wait: float = WAIT, now: datetime.datetime | None = None) -> str | None:
    """A person asked to replace a damaged claude.json ("Replacing a damaged file"). Returns the name the damaged copy is
    kept under, beside the fresh file; None when the file can be read now or is missing (nothing replaced: write as
    usual). Raises LockBusy or OSError when nothing could be done; the damaged copy is never deleted."""
    path = os.fspath(path)
    with settings_file_lock(path, wait):
        try:
            load(path)
            return None
        except Unreadable:
            pass
        base = os.path.join(os.path.dirname(os.path.abspath(path)), damaged_name(path, now))
        for n in range(1, 101):
            kept = base if n == 1 else f"{base}-{n}"
            if not os.path.lexists(kept):
                break
        else:
            raise OSError(f"no free name to keep the damaged {path} under")
        _move_aside(path, kept)
        try:
            write_private(path, json.dumps({**empty(), "showLock": bool(show_lock)}, indent=2))
        except BaseException:
            os.rename(kept, path)   # nothing changed
            raise
        return os.path.basename(kept)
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
write (and says why when it is `Unreadable`). Replacing a damaged file (a person asked for it) is
`replace_damaged(settings_file(), show_lock)`, never a `write_private` over it.

## Where it is implemented

- macOS launcher: `JBTheatreTools/Sources/JBTheatreTools/SettingsFileLock.swift`, used by
  `ClaudeSettingsFile.setSuiteShowLock`, `setAppShowLock` and `replaceDamaged` (`ClaudeLink.swift`).
- Windows launcher: `JBTheatreToolsWin/Core/SettingsFileLock.cs`, used by `ClaudeSettingsFile.SetSuiteShowLock`,
  `SetAppShowLock` and `ReplaceDamaged` (`Core/ClaudeLink.cs`). Where tests run it on macOS it takes the same `flock`
  lock; tests that run only on Windows check the `LockFile` branch and the Python `msvcrt` branch against it.
- Both launchers' tests run the Python reference above as a second process against their own writer (edits, holding
  the lock, the schema check and the replace step), where a Python is available without installing anything; where
  there is none those tests are shown as skipped.
