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
5. **Never replace an unreadable `claude.json` by yourself.** If the file exists but can't be read, isn't plain UTF-8,
   isn't JSON, isn't a JSON object, breaks one of the reading rules or its `schema` isn't exactly the integer 1 (see
   [Reading](#reading-claudejson)), the write fails and the file is left exactly as it is (and so when it couldn't be
   read just now: *busy*, below): writing a fresh file over it would drop every app's permissions, every show lock and
   Claude's switch. Only a missing file starts a fresh one: `{"schema": 1, "enabled": false, "showLock": false,
   "apps": {}}` plus the change. The one exception is a person asking for it: see
   [Replacing a damaged file](#replacing-a-damaged-file).

## Reading `claude.json`

Every reader (Stagehand, every app, both launchers) reads the file the same way:

- **Plain UTF-8 without a byte order mark, decoded strictly, then parsed.** A file that starts with a UTF-8 byte order
  mark (`EF BB BF`), isn't valid UTF-8 (a strict decode: no replacement characters, no encoded surrogates, no overlong
  forms) or holds a NUL byte (UTF-16 and UTF-32 always do; a JSON text never does) is damaged. Python:
  `raw.decode("utf-8")`, then `json.loads(text)`; never `json.loads(raw)`, which takes a BOM and UTF-16/32 on bytes.
  Swift: refuse the BOM and NUL, check that `String(decoding:as: UTF8.self)` gives back the same bytes, then
  `JSONSerialization` (which would otherwise take a BOM and UTF-16/32). .NET: refuse the BOM, decode with
  `new UTF8Encoding(false, throwOnInvalidBytes: true)`, then `JsonNode.Parse` the text. Every writer writes UTF-8
  without a BOM.
- **Only JSON every reader parses the same way.** Each of these makes the file damaged, because the readers would
  otherwise disagree about what it says (Python takes the last of two equal names, JSONSerialization the first; Python
  reads `NaN` and `1e400`, the others refuse them):
  - `NaN`, `Infinity` or `-Infinity` (not JSON), or a number too large for a 64-bit float (it would read as infinity:
    `1e400`, `-1e400`, an integer of hundreds of digits). Python: `parse_constant` that raises, a check that every
    float is finite and every int converts to a float; and `allow_nan=False` when writing. Swift: JSONSerialization
    refuses most of them, the launcher checks the rest. .NET: `JsonElement.TryGetDouble` must give a finite value.
  - A name twice in one object, at any depth, compared once escapes are decoded, as Unicode text in normal form C
    (`"a"` and `"\u0061"` are one name; so are `"\u00e9"` and `"e\u0301"`). Python: an `object_pairs_hook` that
    raises. .NET: `JsonDocumentOptions.AllowDuplicateProperties = false`, then the normal form C check. Swift: the
    launcher reads the names itself (a `[String: Any]` can't hold two names Swift calls equal).
  - A `\u` escape that is half of a surrogate pair (`"\ud800"` alone, or a low half first). A whole pair
    (`"\ud83d\ude00"`) is fine. Python: `json.loads` takes a lone one, so every name and string is encoded as UTF-8,
    which refuses it. .NET: reading the string throws. Swift: JSONSerialization refuses it, and the launcher checks.
  - Objects and arrays nested more than 64 deep, the top-level object counting as 1 (64 is .NET's `MaxDepth`
    default; Python's `json` raises `RecursionError`, not `ValueError`, when it runs out of stack far deeper, so the
    reference catches that and also counts the depth).
  - `apps` that is there but isn't an object (`null` included), or an app's entry under `apps` that isn't an object.
    A missing `apps` is fine (no app has its own settings yet).
- **A link at `claude.json` to something that isn't there is damaged**, not missing (fail closed): opening it says "not
  found", but something is at the path (`lstat` finds it; .NET `FileInfo.LinkTarget`; Python `os.path.lexists`). A
  link to a readable file is read through, like any file; a writer's atomic replace puts a plain file in its place.
- **Busy (Windows):** a read refused for a moment (a sharing violation, or access refused while an antivirus scan has
  the file) is tried again, up to 5 reads 50 ms apart; if it is still refused the file is *busy*, not damaged. Show
  lock still counts as on (fail closed: installs and updates are refused, a write fails), but the words are "Couldn't
  read Claude's settings file right now, so show lock is treated as on. Try again in a moment." and no replace is
  offered. A launcher's command line refuses with those words and the exit code show lock gives that verb.
  Python: `Busy`, a kind of `Unreadable`, raised only on Windows.
- **Schema 1 is exactly the integer 1.** `1` is schema 1; `1.0`, `1.5`, `1e0`, `true` and `"1"` are not. Python:
  `type(x) is int and x == 1` (`bool` is a subclass of `int`, and `1.0 == 1`, so `x == 1` alone is wrong). Swift: an
  integer `NSNumber` (not a `CFBoolean`, not a double, not an `NSDecimalNumber`) equal to 1. .NET: a JSON number
  written without `.`, `e` or `E` whose value is 1.
- **`showLock`** (the suite-wide one, and each app's own under `apps.<app id>`): JSON `true` is on; JSON `false`, or no
  `showLock` at all, is off; anything else (`1`, `1.0`, `"true"`, `null`, …) counts as on, as a damaged file does (fail
  closed). Python: `value is not False` once the key is there (`show_lock_on` below). Swift: a `CFBoolean`, never
  `as? Bool` (that takes the numbers 1 and 0 too). .NET: a JSON `true` or `false` token. A writer that sets it writes
  `true` or `false`, over whatever was there.
- **Missing:** nobody has turned anything on (every switch creates the file): Claude is off, show lock is off.
- **Damaged** (it exists but can't be read, isn't JSON, isn't a JSON object, breaks a rule above or isn't schema 1):
  **fail closed.** Claude
  counts as not connected (everything Claude asks for is refused), and **show lock counts as on** for every app,
  including an app's own equipment sends that don't go through Claude (Stagehand's `show_lock_state` says `"unknown"`
  and `is_show_locked(strict=True)` treats that as locked). A launcher can't share its show lock while the file is
  damaged. Whenever the file is damaged (checked at start and whenever the window comes forward) a launcher's lock
  banner says "Claude's settings file is damaged, so show lock is treated as on for apps." and offers to replace the
  file; while one of its show lock writes waits on the damaged file it says "Launcher locked." or "Launcher unlocked."
  followed by "Claude's settings file is damaged, so show lock can't be shared with apps." instead. A launcher's unlock that is still waiting to be written keeps waiting (and keeps saying so)
  until the file can be read again or is replaced, because the apps still take the damaged file as locked. Every app's
  own show lock counts as on too: a launcher leaves every app out of Update All and automatic updates, as it does an
  app whose own lock is on, and each row says "Claude's settings file is damaged: treated as show lock on". A
  launcher's command line refuses every verb show lock pauses (installs, updates, uninstalls, `--install-file`,
  `--restore-all`, `--self-update`) for every app, with the exit code show lock gives that verb and "Claude's settings
  file is damaged, so show lock is treated as on. Open the launcher and use Replace Damaged File." Its `status` action
  says `apps_show_lock: true` and `claude_settings_damaged: true` (`false` while the file can be read or is missing).
  A launcher's window refuses the same actions (Install, Update, Uninstall, Roll back, Import Setup, Restore and its
  own update), the way its own show lock does, saying "Claude's settings file is damaged, so show lock is treated as on.
  Use Replace Damaged File." It reads the file again at each of them, so a file mended or replaced elsewhere lets them
  go ahead at once.

### Cases every reader is tested with

The launchers' tests (macOS and Windows, one shared list) and the Python reference below are run on these; a reader that
differs on any of them reads a different file from the others.

| File text | Read as |
| --- | --- |
| `{"schema": 1, "showLock": false, "showLock": false}` (a name written twice) | damaged |
| `{"schema": 1, "showLock": false, "\u0073howLock": false}` (the second name written with a `\u` escape) | damaged |
| `{"schema": 1, "\u0073howLock": false, "show\u004cock": false}` (both written with escapes) | damaged |
| `{"schema": 1, "caf\u00e9": 1, "cafe\u0301": 2}` (equal only in normal form C: `é` and `e` + U+0301) | damaged |
| `{"schema": 1, "café": 1, "cafe\u0301": 2}` (one written plainly, one with an escape) | damaged |
| 64 nested objects and arrays, the top-level object counting as 1, the deepest one empty | readable |
| 64 nested, a scalar (`1`) in the deepest | readable |
| 65 nested, the deepest one empty | damaged |
| 65 nested, a scalar in the deepest | damaged |

A launcher's window and command line also agree on `showLock` itself: a readable file with the suite-wide `showLock` on
(JSON `true`, or anything that isn't `false`) refuses installs, updates, uninstalls, `--install-file`, `--restore-all`
and `--self-update`, with the launcher's own lock off, so a lock turned on in Stagehand while a launcher's window is in
the background still stops an install or update that is already downloading. An app's own `showLock` doesn't: it only
leaves that app out of Update All and automatic updates (and out of one already running: it is asked again before each
download and each install). `--install` reads the lock before the download and again right before it installs, as
`--self-update` does; `--install-file` reads it before it starts and again once the file is verified.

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
3. Remove the temporary files a writer that crashed or lost power left beside `claude.json`: names that start with
   `claude.json.` or `.claude.json.` and end with `.tmp`, plain files only (never a link or a folder), last changed
   more than a day ago. (Never the lock file or a kept damaged copy: neither ends with `.tmp`.) Then read
   `claude.json`. Missing: start from the fresh file above. Unreadable or busy: let go of the lock and fail (rule 5).
4. Change your part, and only your part.
5. Write a new temporary file in the same folder (owner-only; on Windows in binary mode, `O_BINARY`, so nothing
   translates the newlines), flush it to disk (`fsync`; on macOS `fcntl(F_FULLFSYNC)` first, because `fsync` there
   leaves the data in the drive's cache, and `fsync` if that is refused; .NET `Flush(flushToDisk: true)`, which is
   `FlushFileBuffers`) and only then replace `claude.json` with it, so a power cut leaves the old copy or the whole new one, never an empty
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
| Windows reads refused for a moment, before the file counts as busy | up to 5, 50 ms apart (at most 0.2 s) |
| A writer's temporary file left behind, removed by the next writer | older than a day |

The longest hold (the replace retries, 9 waits of 50 ms) is well inside the longest wait, so a waiter only times out
when something is really wrong. A program with a window makes the 2 s write off its UI thread: the switch takes effect at once in the
program itself, and the result (saved, or the failure with a Retry) follows.

## Replacing a damaged file

Only when a person asks for it (never by itself), after a confirmation that says what is lost. The launchers offer
it from the lock banner ("Replace Damaged File") whenever the file is damaged; Stagehand offers its
own. Every program does exactly this:

1. Take the lock (the normal wait, 2 s).
2. Remove stale temporary files as in step 3 of [Steps](#steps). Read `claude.json` again. If it can be read now, or
   is missing, replace nothing: let go, and write the change as usual (a missing file starts fresh). If it is busy,
   replace nothing and say it couldn't be read right now. If a link is at `claude.json` (to nothing, or to a file
   elsewhere), replace nothing: say that a link is there, and the person removes it (or puts back the file it points
   to).
3. Write a fresh schema 1 file to a temporary file as in step 5 of [Steps](#steps) (flushed to disk), but don't
   replace anything yet: `{"schema": 1, "enabled": false, "showLock": true, "apps": {}}`. Claude stays switched
   **off** until the person turns it on in Stagehand. **`showLock` is always `true`**, whatever the replacing program's
   own show lock is: every reader took the damaged file as show lock on, and the fresh file keeps that until a person
   turns it off. No app entries: every app's Claude permissions go back to their defaults and **every app's own show
   lock is off** (the suite lock covers them). The confirmation says so ("A new file will have show lock on for apps
   and Claude switched off. …"). A launcher whose own lock is off takes the file's lock on as soon as it is replaced,
   so it is turned off there, with the usual question, when the person is ready.
4. Keep a copy of the damaged file in the same folder as `claude.json.damaged-<UTC time>`, the time as
   `yyyyMMddTHHmmssZ` (for example `claude.json.damaged-20261209T155221Z`); if that name is taken, add `-2`, `-3` and
   so on. Never over an existing file, and **never delete the damaged copy**: it is the only record of what was set.
   Make it a hard link (`link`; Windows `CreateHardLink`) where the volume has them; where it doesn't (macOS FAT and
   exFAT refuse `link` with `ENOTSUP`, errno 45), copy the bytes into a file created with `O_EXCL` (.NET
   `FileMode.CreateNew`). An existing name (`EEXIST`) means try the next one. Flush a copied file to disk as the
   temporary file is; on macOS and Linux flush a hard link's file too (an NTFS link needs no flush). If no copy can be
   kept, remove the temporary file and stop: nothing has changed. A folder where `claude.json` should be
   can't be copied: nothing is replaced, and the person moves it away.
5. Replace `claude.json` with the temporary file, in one step (`rename`; .NET `File.Move(…, overwrite: true)`; on
   Windows tried again as in step 5 of [Steps](#steps)). `claude.json` is never missing on the way: until this step it is the
   damaged file, which every reader takes as show lock on, and after it the fresh one. If the replace fails, remove the
   temporary file: `claude.json` is still the damaged file (the kept copy stays; it is the same bytes).
6. Let go of the lock. Tell the person: "Show lock is on for apps, as it was while the file was damaged. Turn it off in
   the launcher when you're ready." (Stagehand: where it turns show lock off), then that every app's own show lock is
   off and its permissions are back to their defaults, that Claude is off, and that the damaged copy is kept beside the
   new file, by name.

## Python reference

Copy this into the bundled module and use it for every write of `claude.json`. Keep any in-process
`threading.Lock` as well, and take it first.

```python
"""claude.json.lock: one writer of claude.json at a time, across processes. See docs/settings-file-lock.md."""
from __future__ import annotations

import contextlib
import datetime
import json
import math
import os
import time
import unicodedata

RETRY_EVERY = 0.020    # seconds between tries for the lock
WAIT = 2.0             # longest wait for the lock: after that the write fails, nothing is written
REPLACE_TRIES = 10     # Windows: a replace refused while a reader has the file open is tried again,
REPLACE_EVERY = 0.050  # this far apart (inside the lock: at most 0.5 s)
MAX_DEPTH = 64         # the deepest nesting of objects and arrays a reader takes (the top-level object is 1)
BUSY_TRIES = 5         # Windows: a read refused for a moment (another program, an antivirus scan) is tried again,
BUSY_EVERY = 0.050     # this far apart (at most 0.2 s), before the file is reported as busy
STALE_TEMP_AGE = 24 * 60 * 60  # seconds: a writer's temporary file older than this was left by one that stopped
_NOFOLLOW = getattr(os, "O_NOFOLLOW", 0)  # a link where the lock file should be is refused, never followed
_BINARY = getattr(os, "O_BINARY", 0)      # Windows: no newline translation in the files this module writes


class LockBusy(OSError):
    """Another writer held claude.json.lock for the whole wait: nothing was written."""


class Unreadable(ValueError):
    """claude.json exists but can't be read: it is never replaced (that would drop every app's settings)."""


class Busy(Unreadable):
    """Windows: claude.json couldn't be read just now (another program or an antivirus scan has it open). Not damaged:
    say "couldn't read Claude's settings file right now", never offer to replace it. Still fail closed (show lock on)."""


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

    def _flush_to_disk(fd: int) -> None:
        os.fsync(fd)                                # FlushFileBuffers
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

    def _flush_to_disk(fd: int) -> None:
        if hasattr(fcntl, "F_FULLFSYNC"):            # macOS: fsync leaves the data in the drive's cache
            try:
                fcntl.fcntl(fd, fcntl.F_FULLFSYNC)
                return
            except OSError:
                pass                                 # refused by this file system: fsync instead
        os.fsync(fd)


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


def _no_constant(name):
    raise ValueError(f"{name} isn't a JSON number")   # NaN, Infinity and -Infinity: not JSON


def _no_repeats(pairs):
    """An object, refused when a name appears twice (compared as Unicode text: \u00e9 and e + \u0301 are one name)."""
    seen = set()
    for name, _ in pairs:
        key = unicodedata.normalize("NFC", name)
        if key in seen:
            raise ValueError(f"the name {name!r} appears twice in one object")
        seen.add(key)
    return dict(pairs)


def _check(data) -> None:
    """The rules json.loads doesn't keep by itself: nesting, half a surrogate pair, a number too large to read."""
    stack = [(data, 1)]
    while stack:
        value, depth = stack.pop()
        if isinstance(value, (dict, list)):
            if depth > MAX_DEPTH:
                raise ValueError(f"it is nested more than {MAX_DEPTH} deep")
            for name in (value if isinstance(value, dict) else ()):
                name.encode("utf-8")                     # UnicodeEncodeError: half of a surrogate pair (\ud800)
            stack.extend((v, depth + 1) for v in (value.values() if isinstance(value, dict) else value))
        elif isinstance(value, str):
            value.encode("utf-8")
        elif isinstance(value, float) and not math.isfinite(value):
            raise ValueError("it has a number too large to read")   # 1e400
        elif type(value) is int:
            try:
                float(value)
            except OverflowError:
                raise ValueError("it has a number too large to read") from None


def _read(path) -> bytes:
    """The file's bytes. Windows: a read refused for a moment is tried again, then Busy."""
    for attempt in range(1, BUSY_TRIES + 1):
        try:
            with open(path, "rb") as f:
                return f.read()
        except PermissionError as e:
            if os.name != "nt" or os.path.isdir(path):
                raise
            if attempt == BUSY_TRIES:
                raise Busy(f"{path} couldn't be read right now ({e})") from e
            time.sleep(BUSY_EVERY)


def load(path) -> dict | None:
    """claude.json, or None when there is none. Raises Unreadable when it exists but can't be read (a link to nothing
    included), isn't plain UTF-8 (a byte order mark, UTF-16/32 or invalid UTF-8), isn't a JSON object, breaks a rule
    (a name twice in one object, half a surrogate pair, nesting deeper than MAX_DEPTH, NaN or a number too large to
    read), isn't schema 1, or has an "apps" that isn't an object or an app entry that isn't one; Busy (an Unreadable)
    on Windows when it couldn't be read just now. A reader that gets Unreadable fails closed: Claude not connected,
    show lock on."""
    try:
        raw = _read(path)
    except FileNotFoundError:
        if os.path.lexists(path):
            raise Unreadable(f"{path} is a link to something that isn't there") from None
        return None
    except Busy:
        raise
    except OSError as e:
        raise Unreadable(f"{path} can't be read ({e})") from e
    if raw.startswith(b"\xef\xbb\xbf"):
        raise Unreadable(f"{path} starts with a byte order mark")
    try:
        text = raw.decode("utf-8")   # strict; never json.loads(raw), which takes a BOM and UTF-16/32
    except UnicodeDecodeError as e:
        raise Unreadable(f"{path} isn't UTF-8 ({e})") from e
    try:
        data = json.loads(text, parse_constant=_no_constant, object_pairs_hook=_no_repeats)
        _check(data)
    except (ValueError, RecursionError) as e:   # RecursionError: nested far too deep for Python's stack
        raise Unreadable(f"{path} isn't JSON a reader takes ({type(e).__name__}: {e})") from e
    if not isinstance(data, dict) or not is_schema_one(data.get("schema")):
        raise Unreadable(f"{path} isn't a schema 1 settings file")
    apps = data.get("apps", {})
    if not isinstance(apps, dict) or not all(isinstance(entry, dict) for entry in apps.values()):
        raise Unreadable(f"{path} has an apps (or an app entry) that isn't a JSON object")
    return data


def dumps(data: dict) -> str:
    """claude.json's text: never NaN or Infinity (no reader takes them)."""
    return json.dumps(data, indent=2, allow_nan=False)


def show_lock_on(entry: dict) -> bool:
    """showLock in the file (entry is the file, or one app's entry under "apps"): true is on; false or none at all is
    off; anything else (1, "true", None...) counts as on (fail closed)."""
    return "showLock" in entry and entry["showLock"] is not False


def _write_temp(path: str, text: str) -> str:
    """A new temporary file beside path, owner-only, flushed to disk. Removed again if it can't be written."""
    tmp = f"{path}.{os.getpid()}.{time.monotonic_ns()}.tmp"
    fd = os.open(tmp, os.O_WRONLY | os.O_CREAT | os.O_EXCL | _BINARY, 0o600)
    try:
        with os.fdopen(fd, "wb") as f:
            f.write(text.encode("utf-8"))
            f.flush()
            _flush_to_disk(f.fileno())
    except BaseException:
        with contextlib.suppress(FileNotFoundError):
            os.unlink(tmp)
        raise
    return tmp


def _replace_with(tmp: str, path: str) -> None:
    """An atomic replace of path by tmp, tried again on Windows while a reader has path open."""
    for attempt in range(REPLACE_TRIES):
        try:
            os.replace(tmp, path)
            return
        except PermissionError:
            if os.name != "nt" or attempt == REPLACE_TRIES - 1:
                raise
            time.sleep(REPLACE_EVERY)


def remove_stale_temporary_files(path, now: float | None = None) -> None:
    """Under the lock: removes the temporary files a writer that crashed or lost power left beside claude.json: names
    that start with "claude.json." or ".claude.json." and end with ".tmp", plain files only (never a link or a
    folder), last changed more than STALE_TEMP_AGE ago. Never the lock file or a kept damaged copy."""
    path = os.path.abspath(os.fspath(path))
    folder, name = os.path.dirname(path), os.path.basename(path)
    now = time.time() if now is None else now
    try:
        entries = list(os.scandir(folder))
    except OSError:
        return
    for entry in entries:
        n = entry.name
        if not (n.startswith(name + ".") or n.startswith("." + name + ".")) or not n.endswith(".tmp"):
            continue
        try:
            if entry.is_file(follow_symlinks=False) and not entry.is_symlink() \
                    and now - entry.stat(follow_symlinks=False).st_mtime > STALE_TEMP_AGE:
                os.unlink(entry.path)
        except OSError:
            pass


def write_private(path, text: str) -> None:
    """A new temporary file in the same folder, owner-only, flushed to disk, then an atomic replace (tried again on
    Windows)."""
    path = os.fspath(path)
    tmp = _write_temp(path, text)
    try:
        _replace_with(tmp, path)
    finally:
        with contextlib.suppress(FileNotFoundError):
            os.unlink(tmp)


def update(path, change, wait: float = WAIT) -> dict:
    """Read -> change(data) -> write, holding the lock. A missing file starts from empty(); an unreadable one raises
    Unreadable and is left as it is; LockBusy when the lock isn't had within `wait`. Nothing is written on any error."""
    with settings_file_lock(path, wait):
        remove_stale_temporary_files(path)
        data = load(path)
        if data is None:
            data = empty()
        change(data)
        write_private(path, dumps(data))
        return data


def damaged_name(path, now: datetime.datetime | None = None) -> str:
    """claude.json.damaged-<UTC time>, e.g. claude.json.damaged-20261209T155221Z."""
    now = now or datetime.datetime.now(datetime.timezone.utc)
    return f"{os.path.basename(os.fspath(path))}.damaged-{now.astimezone(datetime.timezone.utc):%Y%m%dT%H%M%SZ}"


def _keep_copy(src: str, dst: str) -> None:
    """dst becomes a copy of src, flushed to disk, never over an existing file (FileExistsError: try the next name). A
    hard link where the volume has them; otherwise (macOS FAT/exFAT: ENOTSUP) the bytes, into a file made with
    O_EXCL."""
    try:
        os.link(src, dst)
    except FileExistsError:
        raise
    except OSError:
        with open(src, "rb") as f:                   # no hard links here: copy it
            data = f.read()
        fd = os.open(dst, os.O_WRONLY | os.O_CREAT | os.O_EXCL | _BINARY, 0o600)
        try:
            with os.fdopen(fd, "wb") as f:
                f.write(data)
                f.flush()
                _flush_to_disk(f.fileno())
        except BaseException:
            os.unlink(dst)                           # the half-made copy, never the damaged file itself
            raise
        return
    if os.name != "nt":                              # the new name reaches the disk with the file (NTFS: no need)
        fd = os.open(dst, os.O_RDONLY)
        try:
            _flush_to_disk(fd)
        finally:
            os.close(fd)


def replace_damaged(path, wait: float = WAIT, now: datetime.datetime | None = None) -> str | None:
    """A person asked to replace a damaged claude.json ("Replacing a damaged file"). Returns the name a copy of the
    damaged file is kept under, beside the fresh file (show lock on, Claude off, no app entries); None when the file
    can be read now or is missing (nothing replaced: write as usual). Raises Busy, LockBusy or OSError when nothing
    could be done (a link or a folder at claude.json included): claude.json is then as it was. claude.json is never
    missing on the way: the fresh file is written first, a copy of the damaged one is kept, and only then does the
    fresh file replace it."""
    path = os.fspath(path)
    with settings_file_lock(path, wait):
        remove_stale_temporary_files(path)
        try:
            load(path)
            return None
        except Busy:
            raise
        except Unreadable:
            pass
        if os.path.islink(path) or (hasattr(os.path, "isjunction") and os.path.isjunction(path)):
            raise OSError(f"{path} is a link, so it is left as it is: remove the link (or put back the file it points "
                          "to) and try again")
        if os.path.isdir(path):
            raise OSError(f"{path} is a folder: no copy of it can be kept, so it is left as it is")
        tmp = _write_temp(path, dumps({**empty(), "showLock": True}))                              # 1. the fresh file
        try:
            base = os.path.join(os.path.dirname(os.path.abspath(path)), damaged_name(path, now))
            for n in range(1, 101):                                                                  # 2. a kept copy
                kept = base if n == 1 else f"{base}-{n}"
                try:
                    _keep_copy(path, kept)
                    break
                except FileExistsError:
                    continue
            else:
                raise OSError(f"no free name to keep the damaged {path} under")
            _replace_with(tmp, path)                                                                 # 3. in one step
        finally:
            with contextlib.suppress(FileNotFoundError):
                os.unlink(tmp)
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

Reading a show lock (the suite's, or an app's own): `show_lock_on(data)` or `show_lock_on(data["apps"][app_id])`, and
on when `load` raises `Unreadable`.

A caller turns `LockBusy` and `Unreadable` into "couldn't be saved" for the person, as it would any other failed
write (and says why when it is `Unreadable`). Replacing a damaged file (a person asked for it) is
`replace_damaged(settings_file())` (the fresh file has show lock on), never a `write_private` over it. A caller tells
`Busy` (an `Unreadable`) apart: "couldn't read Claude's settings file right now", and no replace is offered for it.

## Where it is implemented

- macOS launcher: `JBTheatreTools/Sources/JBTheatreTools/SettingsFileLock.swift`, used by
  `ClaudeSettingsFile.setSuiteShowLock`, `setAppShowLock` and `replaceDamaged` (`ClaudeLink.swift`).
- Windows launcher: `JBTheatreToolsWin/Core/SettingsFileLock.cs`, used by `ClaudeSettingsFile.SetSuiteShowLock`,
  `SetAppShowLock` and `ReplaceDamaged` (`Core/ClaudeLink.cs`). Where tests run it on macOS it takes the same `flock`
  lock; tests that run only on Windows check the `LockFile` branch and the Python `msvcrt` branch against it.
- Both launchers' tests run the Python reference above as a second process against their own writer (edits, holding
  the lock, the schema check, every reading rule above and the replace step), where a Python is available without installing anything; where
  there is none those tests are shown as skipped.
