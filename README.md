# JBTheatreTools

A single desktop **launcher / installer** for James Breedon's app suite — one app that
downloads, installs, updates, and launches the tools from their GitHub Releases, so a machine
can get the whole toolkit from one place.

Native desktop apps for **macOS + Windows**, kept at parity (mac SwiftUI + Windows WinForms),
built by James Breedon & Claude Code.

> **Status: v1**, macOS + Windows at parity.

## What it does

- Show the catalog of tools and their latest released versions.
- Download the right asset for the current OS/arch from each tool's GitHub **Releases**, then
  install / launch it, with update checks.

### Managing the suite

The same features on every launcher (the few that don't apply to Android are marked *desktop*):

- **Find & filter** — a search box (⌘F / Ctrl+F; Esc clears) matches every word against each app's name,
  description and section, and a status filter shows All / Installed / Updates / Not installed, with a
  "3 of 24 apps" count. Reordering is paused while a filter is on.
- **Release notes in the launcher** — every release of an app, newest first, with its date and notes;
  releases newer than yours are marked "New since your version".
- **Download sizes and release dates** — each row shows how old the latest release is and how big its
  download is, and Update All / Download All show the total download. On Android the Updates tab has
  "Update all" and "Install every app" (every app not installed yet, plus the pending updates), each with its
  count and total download; first installs show Android's own install dialog for each app.
- **Hold an app at its version** — Update All, automatic updates and update notifications leave a held app
  alone (it shows "Held" instead of "Update") until the hold is released.
- **Show lock** — for show time: installs, updates, roll backs, uninstalls and imports are paused, and so are
  scheduled checks and automatic updates, while launching still works (⌘L / Ctrl+L). Turning it off asks
  first. The command line honours it too.
- **One-click roll back** — go back to the version you had before the last update; the app is
  then held there. **Install version** picks any older release; on Windows and Mac a release with no build of the edition
  shown for this computer is listed greyed out, with the reason. Android can't install an older version over a
  newer one, so there the app is removed first (asked first — its saved settings on the device are reset) and the
  older version installs straight after.
- **Find anything** *(desktop)* — Find at the top of the sidebar (⌘K / Ctrl+K) goes to any app, page or setting by any
  word you might use for it. Settings, Activity, Updates and the rest are pages in the one window; groups in the sidebar
  fold away, and so does the sidebar.
- **Arrange the list** — pin apps to the top, hide apps from the list (they wait on the Hidden page; Show hidden apps on Android), move
  apps up or down within their section (Reset app order undoes it), fold sections and move them, and choose a list
  or grid view (the switch above the apps). On Android it's all in each app's details (tap or long-press) and on the section headings.
- **Activity history** — installs, updates, downgrades, uninstalls and failures, newest first, with times
  (⌘Y on macOS, Ctrl+H on Windows).
- **Export / import a setup** — save which apps (and editions) are installed, their versions, holds and
  the list layout to a small JSON file; importing it on another machine previews exactly what will be
  installed or skipped before anything happens. Any launcher reads any other's file.
- **Scheduled checks** — while the launcher is open it checks again every hour, 4 hours (default), 12 hours
  or once a day (with "Check for updates" set to Every launch). A check that fails in the background leaves
  the list as it was. On Android, background checks run on Wi-Fi.
- **Update notifications** *(opt-in)* — a system notification when a check finds new updates while the
  launcher is in the background, once per version. The system asks for permission only when you switch
  them on.
- **Automatic updates** *(opt-in)* — after each check, updates install on their own: never for held apps or
  under show lock. On the desktop, never for an app that's open. On Android (12 or later; About → "Install updates
  automatically") apps installed from the launcher update without the install dialog, after a check while the
  launcher is open and in the background while the device is charging, on Wi-Fi and not in use (updating closes an
  app that's open). An update Android would only do after asking is left with its Update button, and Google Play
  Protect may first ask to scan a build it hasn't seen.
- **Run translated** *(desktop, Apple silicon Macs and ARM64 Windows PCs)* — per app edition, from its ⋯ menu:
  on a Mac, "Open as Intel (Rosetta)" for a universal app (the launcher and its menu-bar menu open it as Intel;
  Finder and the Dock still open it as Apple silicon) or "Use the Intel Build (Rosetta)" for an edition with its
  own Intel build (reinstalled as that build — asked first); on Windows, "Use the x64 build (emulated)" (the x64
  build is installed and Windows emulates it). An edition with no native build uses the translated one automatically. The row
  says when an app runs translated; the build is verified exactly like any other. If Rosetta isn't installed,
  the launcher offers to install it.
- **Cancel and Stop** — cancel a single download; Stop ends an Update All / Download All after the app that's
  installing.
- **Disk-space check** — before a download, the launcher makes sure there's room for it (and for unpacking
  it), and says how much more space is needed instead of failing half-way.
- **Storage** — how much the installed apps and the download cache take, and a button to clear the cache.
- **App details** — version, install date, location, size on disk, latest release and download size,
  previous version and hold state (desktop: with Show in Finder / Explorer).
- **Quick launch** — a menu-bar icon on macOS and a Launch submenu in the Windows tray (optionally always
  shown) open any installed app directly; on Android up to four installed apps, most recently opened
  first, become shortcuts on the launcher's icon.
- **Keyboard shortcuts** *(desktop)* — find (⌘K / Ctrl+K), filter the apps (⌘F / Ctrl+F), refresh (⌘R / F5),
  update all (⌘U / Ctrl+U), show lock, activity, settings (⌘, / Ctrl+,) and list / grid view (⌘1 ⌘2 / Ctrl+1 Ctrl+2).
- **Diagnostics** — one click copies (or on Android shares) a plain-text support summary: versions,
  settings and every app's state, with no log lines and no download host. A separate Copy detailed
  log adds the recent log lines (read it before sending, as log lines can contain file names). Your
  home folder is shown as `~` in either (on Android the launcher's own storage is `~`, and shared
  storage `<shared storage>`). The token and passphrase are never
  included, and token-shaped strings in log lines are masked.
- **The launcher updates itself** — Update in the banner (or Settings) downloads and verifies the new build like any
  app, puts it in place of the running launcher — same folder, same name, so the Dock, Launchpad, shortcuts and pins
  keep working — and restarts into it; apps that are open keep running. If the new version doesn't start, the old one is
  put back. It waits while installs run and under show lock. Once the new version has started, the previous one goes to
  the Bin (macOS) or is deleted (Windows); if it didn't restart straight away (installs were running, or it was updated
  from the command line) the previous version stays beside it as "….old" until the next update — delete it any time. If the launcher can't change its own folder — a standard user in /Applications, a copy
  macOS runs straight from a download, Program Files without admin rights — the verified build is saved to Downloads
  instead. The command line does the same with `--self-update`. Android updates itself too.
- **What's new in the launcher** — after the launcher updates itself it offers, once, the notes of every
  release since the version you had.
- **Back up / restore every app's settings** *(desktop)* — Backup & setup → Back up all apps… asks each installed app
  to save its settings (`<app> --settings-export`) and adds the launcher's own, all in one
  `JB Theatre Tools backup <date>.jbtt-backup` file. Saved passwords go in only when you tick "Include saved
  passwords", sealed with an optional passphrase (PBKDF2-SHA256 + HMAC-SHA256). A backup is never partial: an app
  that couldn't be checked is named with Retry, and Back up… waits until it has been checked or you untick it. If an
  app, the launcher's settings or a saved password can't be saved, no file is written and one already there isn't
  changed; the result names each and offers Retry or the list again, to untick it. An app that says it can't read some
  of its own settings counts as one that couldn't be checked; if it is only its saved passwords, they are named and the
  rest can still be saved without them. Restore all apps… shows what the
  file holds, offers to install apps that aren't installed yet, asks you to quit apps that are open, asks for the
  passphrase once, then restores each app (each keeps a copy of its current settings first) and the launcher's own
  settings last, with one combined result. A Mac backup restores on Windows and the other way round. An app whose
  version can't back up yet says so, and is left out. The command line does the same with `--backup-all` /
  `--restore-all`: a `--backup-all` that can't save everything names what it couldn't, writes no file and exits 1
  (leave a part out with `--apps`, `--no-launcher` or without `--include-passwords`). Ctrl+C during `--restore-all` lets
  the app being restored finish, leaves the rest untouched and exits 130.
- **Claude and Stagehand** *(desktop)* — Stagehand, installed like any app, sets which apps Claude can use and what
  it may do in each. The launcher keeps a stable command for every installed app that can work with Claude, in
  `connectors.json` next to the install list (on Windows through a folder link that follows updates; each entry's
  `path` is the program itself, for a process running as administrator, which Windows won't let follow that link), shares
  show lock with Stagehand and the apps through `claude.json` ("Show lock for every app" in Settings → Claude, and each
  app's own Show lock in its ⋯ menu, marked with a lock on its row or tile), and has Open Stagehand in Settings → Claude
  once Stagehand is installed. If `claude.json` is damaged, show lock can't be shared with the apps until
  Replace Damaged File puts a fresh one in its place (Claude off, permissions back to their defaults, the damaged copy
  kept beside it); the file's lock is described in [docs/settings-file-lock.md](docs/settings-file-lock.md). Every launcher run (the window, or any command) checks those links and remakes
  one that's missing or out of date, and launcher processes running at once take turns, so none undoes another's
  install.
- **Dashboard web trigger** *(desktop, from 1.36.0)* — a Show Dashboard (Node-RED) "Saved action" button can drive the
  launcher on a show computer: `open-<app id>` opens an installed app you ticked under Settings → Dashboard web trigger →
  "Apps a button may open" (none are ticked to start with; one that's already open isn't opened twice), `show-lock-on`
  turns show lock on exactly as ⌘L / Ctrl+L does (there's deliberately no "off": a person at the computer turns it off), and
  `status` answers in one line — show lock, apps installed, updates waiting from the last check (it never goes online) and
  the launcher's version. Same contract as every suite app: `POST http://<computer>:42154/actions/<id>[?reply=text]` with
  a JSON body (`{}` or `{"token": "…"}`; `X-Token` / `Authorization: Bearer` work too), `GET /actions` lists the ids;
  replies 200 done · 502 it failed · 400 not a JSON request · 403 token or a web-page request · 404 no such action ·
  409 busy (one press at a time, or that app is being installed) · 422 not installed. Off until you switch it on;
  127.0.0.1 unless you choose another address of the computer, and any address but 127.0.0.1 (one network address, or
  every address, 0.0.0.0) only with a token, which is
  kept in the Keychain / Credential Manager, never shown back, compared in constant time and never logged (it goes in a
  settings backup as a password). Requests from a web page (an `Origin` header, a non-JSON body, a DNS name in `Host`) are
  refused, the port is never shared with another program, and it listens in the launcher's window or its hidden copy — never
  from any other command line. *(From 1.37.0)* dashboard buttons keep working when the launcher is closed, and after a
  restart: switching the trigger on registers a hidden copy (`--trigger-host`: the web trigger only, no window, no Dock
  or tray icon) that Stagehand keeps running — install Stagehand for this. Whichever of the window and the hidden copy
  has the port answers; the other tries again every 3 seconds, so the window answers while it's open and the hidden copy
  takes over when it closes. Settings says who is answering presses; switching the trigger off removes the hidden copy.
  Settings has a short guide.
  Not on Android: the dashboard and Node-RED run on a show computer, not a phone or tablet.
- **Set up a computer that has no internet** *(desktop)* — on a computer with internet, Download for Another Computer
  (Backup & setup, or an app's ⋯ menu) saves an app's newest release for Windows or macOS, in a folder of its own, with
  the two files that vouch for it. Copy that folder to the other computer and choose Install from a File there: the
  launcher works out the app, edition and version from the signed files, and refuses anything that was changed, renamed
  or made for another kind of computer.
- **The same from the command line** *(Mac and Windows)* —
  `--installed --json` and `--list --json` list apps by catalog id (`--list --json` also gives every platform's file
  name for each edition); `--install-file <id> <file> --tag vX.Y.Z` installs a build copied onto a
  Mac or PC with no internet, checked against the release's own signed `SHA256SUMS` + `SHA256SUMS.minisig` (copied with
  it, or `--sums <path>`). It checks and installs its own private copy of the file, so an altered file,
  another app's, version's or platform's build, or one without its signature is refused (exit 6) and nothing changes.
  Show lock stops it (exit 7), also when it is turned on while the file is being checked.
  The computer that does the copying fetches those three files with
  `--download <id> --tag vX.Y.Z --asset <file name> --to <folder> [--json]`: any platform's build (a Windows exe from a
  Mac, a Mac zip from a PC): a full release needs no passphrase, and a development build uses this launcher's saved token or suite passphrase (never printed); each is verified with the same rules before it
  reports success (a failure leaves the folder as it was; on Windows a second `--download` into the same folder waits,
  then refuses, and one that finds an earlier interrupted download it can't tidy up stops and names its staging folder: the earlier copy of the files is in that folder's `.previous`: run the download again (it tidies up, and an earlier copy you already put back by hand is recognised), or delete the staging folder to discard the earlier copy); `--json` answers `{"path","sums","sig","size","sha256"}`.
  `--edition light|full` picks a Light/Full app's edition for `--install`, `--install-file`, `--uninstall` and
  `--download` (default: its first). Every command exits with a fixed code (listed in `--help`: 0 ok, 2 usage, 3 no access, 4 not found, 5 download,
  6 rejected, 7 show lock on (on a Mac only for `--install-file`: the other commands exit 1), 8 busy, 9 the app is open, …) and a one-line `error:` message. When the download server is busy the command exits 5
  with "The download server is busy. Try again in a minute." (the server's Retry-After, up to a day, changes only the
  wording; nothing retries on its own). `--list` stops at the busy answer and marks the rest "busy".
  `--server <url>` picks another download server: https only (plain http only to this computer — 127.0.0.1, ::1,
  localhost), and it never gets the saved passphrase, which goes only to the configured download server (full releases
  only there, unless you pass `--server-pass`, which is refused for plain http to another computer).
  An install, update or removal made from the command line shows in an open launcher window straight away. The
  command line never installs over or removes an app that's open (exit 9): the window asks you to close it first.
  A headless helper (Claude's connector, a Stagehand remote operation) doesn't count as open: the update goes ahead,
  and on Windows the old version stays until the helper stops.

## App catalog (the installable apps it launches)

| App | Repo | Download assets |
|-----|------|-----------------|
| HELO Control | `JAMEZJB/HeloControl` | `HeloControl-macOS.zip`, `HeloControl-Windows-{x64,arm64}.exe` |
| Cisco Switch Tools | `JAMEZJB/CiscoSwitchTools` | `Cisco.Switch.Tools.macOS.universal2.zip`, `Cisco.Switch.Tools.{x64,arm64}.exe` |
| NETGEAR Switch Tools | `JAMEZJB/NetgearSwitchTools` | `NetgearSwitchTools-macOS.zip`, `NetgearSwitchTools-Windows-{x64,arm64}.exe` |
| MikroTik Router Tools | `JAMEZJB/MikroTikRouterTools` | `MikroTikRouterTools-macOS.zip`, `MikroTikRouterTools-Windows-{x64,arm64}.exe` |
| Cisco Brother Labels | `JAMEZJB/CiscoBrotherLabels` | `CiscoBrotherLabels-macOS.zip`, `CiscoBrotherLabels-Windows-{x64,arm64}.exe` |
| Machine Inventory | `JAMEZJB/ShowMachinesInventory` | `MachineInventory-macOS.zip`, `MachineInventory-Windows-{x64,arm64}.exe` |
| Network Port Map | `JAMEZJB/NetworkPortMap` | `NetworkPortMap-macOS.zip`, `NetworkPortMap-Windows-{x64,arm64}.exe` |
| Projector Control | `JAMEZJB/ProjectorControl` | `ProjectorControl-macOS.zip`, `ProjectorControl-Windows-{x64,arm64}.exe` |
| Show Dashboard | `JAMEZJB/ShowDashboard` | `ShowDashboard-macOS.zip`, `ShowDashboard-Windows-{x64,arm64}.exe` |
| Show Handbook | `JAMEZJB/ShowHandbook` | Light: `ShowHandbook-macOS.zip`, `ShowHandbook-Windows-{x64,arm64}.exe` · Full: `ShowHandbook-Full-macOS-{arm64,x64}.zip`, `ShowHandbook-Full-Windows-x64.zip` |
| PSN Tools | `JAMEZJB/PSNTools` | Light: `PSNTools-macOS.zip`, `PSNTools-Windows-{x64,arm64}.exe` · Full: `PSNTools-Full-macOS-{arm64,x64}.zip`, `PSNTools-Full-Windows-x64.zip` |
| DMX Tools | `JAMEZJB/DMXTools` | `DMXTools-macOS.zip`, `DMXTools-Windows-{x64,arm64}.exe` |
| Desk Convert | `JAMEZJB/DeskConvert` | `DeskConvert-macOS.zip`, `DeskConvert-Windows-{x64,arm64}.exe` |
| NDI Tools | `JAMEZJB/NDITools` | Light: `NDITools-macOS.zip`, `NDITools-Windows-{x64,arm64}.exe` · Full: `NDITools-Full-macOS-{arm64,x64}.zip`, `NDITools-Full-Windows-x64.exe` |
| PowerCalc | `JAMEZJB/PowerCalc` | `PowerCalc-macOS.zip`, `PowerCalc-Windows-{x64,arm64}.exe` |
| Show Control Tools | `JAMEZJB/ShowControlTools` | `ShowControlTools-macOS.zip`, `ShowControlTools-Windows-{x64,arm64}.exe` |
| ShowNet Scanner | `JAMEZJB/ShowNetScanner` | `ShowNetScanner-macOS.zip`, `ShowNetScanner-Windows-{x64,arm64}.exe` |
| Timecode Tools | `JAMEZJB/TimecodeTools` | `TimecodeTools-macOS.zip`, `TimecodeTools-Windows-{x64,arm64}.exe` |
| PDF Tools | `JAMEZJB/PDFTools` | Light: `PDFTools-macOS.zip`, `PDFTools-Windows-x64.exe` · Full: `PDFTools-Full-macOS-arm64.zip`, `PDFTools-Full-Windows-x64.zip` |
| Image Tools | `JAMEZJB/ImageTools` | Light: `ImageTools-macOS.zip`, `ImageTools-Windows-{x64,arm64}.exe` · Full: `ImageTools-Full-macOS-arm64.zip`, `ImageTools-Full-Windows-{x64,arm64}.zip` |
| Surtitle Tools | `JAMEZJB/SurtitleTools` | Light: `SurtitleTools-macOS.zip`, `SurtitleTools-Windows-{x64,arm64}.exe` · Full: `SurtitleTools-Full-macOS-{arm64,x64}.zip`, `SurtitleTools-Full-Windows-x64.zip` |
| Convert Tools | `JAMEZJB/Convert` | `convert-macOS.zip`, `convert-Windows-{x64,arm64}.exe` |
| Rename Tools | `JAMEZJB/RenameTools` | `RenameTools-macOS.zip`, `RenameTools-Windows-{x64,arm64}.exe` |
| Repo Radar | `JAMEZJB/RepoRadar` | `RepoRadar-macOS.zip`, `RepoRadar-Windows-{x64,arm64}.exe` |
| Stagehand | `JAMEZJB/Stagehand` | `Stagehand-macOS.zip`, `Stagehand-Windows-{x64,arm64}.exe` (desktop only) |
| Drive Atlas | `JAMEZJB/DriveAtlas` | `DriveAtlas-macOS.zip`, `DriveAtlas-Windows-{x64,arm64}.exe` (desktop only) |

Asset names differ per app, so the launcher resolves the right one for the current OS/arch. An app listed
ahead of its first release shows "No release" and becomes installable once a build ships.

PDF Tools Full and Image Tools Full have no build for Intel Macs. There the row says so instead of offering a
download or an update; a Full edition already installed stays as it is and still opens, and Light can be installed
next to it.

## Downloads

The launcher itself ships on **its own** Releases page: macOS `.app` (zipped) and Windows `.exe`.

**Verified downloads:** every app the launcher installs (and its own updates) is checked before it can run.
The download's size and SHA-256 must match the release's `SHA256SUMS`, and that manifest must carry a valid
**minisign** signature — made offline with the suite's release key, whose public half is embedded in the
launcher — naming that exact release. A tampered download, a swapped file, or a release that wasn't signed
with that key is refused. On macOS and Windows the download is checked against the signed hash once more right
before it is unpacked, so a file changed while the launcher waited (for an open app to be closed, say) is never
installed. Installing an older version from the version picker still requires a valid
signature when one is published; releases that predate signing are allowed; on Windows and Mac a warning comes first (before any app is closed,
with Cancel as the safe answer) saying it can't be fully verified.
(This logic is unit-tested against a real signed release: `swift test` in `JBTheatreTools/`, and
`dotnet test JBTheatreToolsWin/Core.Tests`.)

**Find apps from Spotlight, Alfred and Windows Search:** apps installed to the launcher's own folder are still
findable. On macOS the launcher keeps a small stand-in for each in `~/Applications/JB Theatre Tools/` (named and
iconed like the app; it opens the real one), as Steam and Chrome do for their apps; an app installed to Applications
needs none. On Windows every installed app has a Start menu entry; remove one from the app's ⋯ menu and it stays
removed. The "Add Desktop shortcuts" setting adds Desktop shortcuts as well.

**Windows updates:** EXE and ZIP downloads are prepared in a separate folder before the installed
version is changed. Failed extraction or metadata publication leaves the previous installation
available. Shortcuts are replaced only after the new install is recorded; a shortcut or old-file
cleanup failure does not discard the new install. Old files that cannot be removed are retained.

**First launch on macOS:** if you downloaded JB Theatre Tools from the browser, Gatekeeper may block it
the first time (it's ad-hoc signed, not notarized). Right-click the app → **Open** → **Open** once; after
that it launches normally. Apps you install **through** JB Theatre Tools are unaffected.

**Where the launcher lives:** run it from wherever you downloaded it and it offers a proper home. On Windows:
**Install** (your per-user apps folder, `AppData\Local\Programs\JB Theatre Tools`, with a Start menu shortcut
and optionally a desktop one; no administrator needed; a copy in Downloads then goes to the Recycle Bin),
**Choose Folder…**, or **Keep Here**. On macOS: **Move to Applications** (your own `~/Applications` when you can't
write to `/Applications`; the downloaded copy goes to the Bin), **Choose Folder…**, or **Keep Here**. A copy that
is already in place — or one you chose to keep — isn't asked again. Settings and installed apps don't move.

## Auth

The apps' source code is private; their builds are not. By default the launcher uses its **built-in
download server**, which serves every **full release** to anyone, with **no passphrase and no GitHub
token**. **Development builds** (pre-releases, marked "dev") need the suite **passphrase**: enter it
once in Settings → Download access (ask the suite owner), then switch on Development builds. Without
it the launcher works normally and offers full releases only. On a Mac, if macOS doesn't let the launcher read its
saved passphrase (the Keychain dialog was denied), checks go on for full releases, no further Keychain dialog appears
in that session, and Settings → Download access says so with **Try Again**. A **GitHub token** mode (paste a
fine-grained PAT, Contents: read) remains available in Settings → Download access, and machines
that already have a token keep using it.

When the download server is busy (it protects its rate limit with HTTP 429, or answers 503), the app's row says
"The download server is busy. Try again in a minute." (or the wait the server names) instead of an HTTP code; a scheduled check stops asking until its
next turn, and Update All starts nothing more (the rest say "Not started: the server is busy.").

Either secret is stored in the macOS **Keychain** / Windows **Credential Manager**, never written
to disk in plaintext, and never logged. Built apps and any downloaded payloads are gitignored and
never committed.
