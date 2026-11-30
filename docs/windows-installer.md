# Windows installer trial

The private x64 installer runs as the current user, without elevation. It adds Urd to Start and
**Settings → Apps → Installed apps**. **Create a desktop shortcut** is an optional, initially
unchecked setup task. Both shortcuts open the same `Start.exe` as the portable release. Setup
does not start a backend, change the portable copy or touch the shared build-tools cache.

## What setup owns

Each named release installs under `%LOCALAPPDATA%\Programs\Urd\<version>`. Start entries, desktop
shortcuts and uninstall registrations include the version, so installing another release alongside
it doesn't redirect or unregister the old copy. Each has its own editable `source/` and build commands.
Normal launches of every release share `%LOCALAPPDATA%\Urd\profile`; build-folder `data/` is ignored.
Only one build may own that profile at a time. New packages include a local `custom` Git branch and
`urd-base` tag, ready before first launch. Setup does not contact a Git server. Launch Urd from Start;
use `Build.cmd` in the installed folder to stage an edit.

Setup refuses to overwrite an installed release or take over an unrelated folder. Stop the copy
from the tray before uninstalling. Uninstall removes the shipped runtime, that release's shortcuts
and its Installed apps entry. It leaves the editable source, build scripts, Git history, custom
builds and profile in place. Reinstalling **the same installer** restores the runtime without
reseeding the source: changed, added and deliberately deleted files remain as the user left them.
The `.urd-install` marker identifies the original portable ZIP by SHA-256. A rebuilt ZIP is not
necessarily identical; give a different release a different version. This is a side-by-side application
trial, not an in-place updater. To review edits or merge a release's source yourself,
see [Track and update your source](source-tracking.md).

## Build from the portable artifact

Use PowerShell on Windows with [Inno Setup](https://jrsoftware.org/isinfo.php) **7.1.1 x64** on the
**builder** only. The builder uses the pinned .NET SDK to regenerate the local Git baseline
from the ZIP's editable files and check its commit ID. It does not reuse the ZIP's Git config,
hooks or history. Installing that baseline needs no Git, SDK or network connection on the target.
First use `Package.cmd` in a fixed source snapshot, or select an already qualified `Urd-win-x64-*.zip`.
Do not point setup at an installed directory or an active profile.

```powershell
.\scripts\windows-installer.ps1 -Package 'C:\releases\Urd-win-x64-example.zip' `
  -Version '0.1.0-trial.1' -Compiler 'C:\tools\Inno Setup\ISCC.exe'
```

The script writes `builds/Urd-<version>-windows-x64-setup.exe`; it does not replace an existing
output. The AGPL source for the app comes from the supplied ZIP, not from a second build of the
working tree. Keep the ZIP and installer hashes together. The trial is unsigned; publication and
signing require separate decisions.

## Qualify on one Windows PC

No second physical machine is required. A disposable **Windows** guest or Sandbox on this PC can
cover native Explorer, Start, Settings, UAC and tray behavior. Do not install into the owner's
account to simulate a clean profile. Do not start or reconfigure another project's VM, stop other
workloads to free memory, or disable Windows security. If no Windows guest is available, continue
with local build/inspection, Linux containers and an isolated Wine prefix for installer behavior.
Wine is not a substitute for the Windows desktop check.

**Checked 2026-11-29 on the one development PC:** the native compiler produced unsigned x64
installers with `asInvoker` manifests. In an isolated Wine prefix, two actual trial installers
created separate Start entries and uninstall registrations. The desktop shortcut was absent by
default and present when selected. Re-running an installed version refused to overwrite it.
Uninstalling one removed only its runtime, links and registration; reinstalling the same artifact
preserved a modified file, a deliberately deleted file and a profile canary. No installer ran in
the host user's Windows profile. The subsequent `0.1.0-trial.3` installer and matching ZIP are
in `builds/private-git-trial/ded91f6/` with their checksums. In a disposable Wine prefix this
installer seeded one clean `custom` commit and no remote before launch; uninstall/reinstall
preserved an additional local commit, an uncommitted deletion and a synthetic profile file.
These are not native Windows desktop, SmartScreen or UAC tests.

In a fresh Windows guest as an ordinary user:

1. Run setup with default choices. Verify there is no UAC prompt, Urd is in Start and Installed
   apps, and there is no desktop shortcut. Start it from the menu; reopening should show the same
   chats. Record any Windows reputation warnings and whether the file was marked as downloaded.
2. Before editing, check that `git status --short` is empty, `git branch --show-current` says
   `custom`, and `git remote -v` is empty. Edit a source file, commit it, deliberately delete
   another file, and create synthetic data. Stop and uninstall
   from Settings. Confirm absence of that release's app registration, shortcuts and `Start.exe`;
   confirm the commit, deletion and data remain. Reinstall with the desktop option selected. Verify
   the desktop shortcut opens this release and that source and data still match.
3. Install a **different** release version alongside it. Check both shortcuts' targets and distinct
   Settings entries. Stop one build before opening the other with the shared per-user profile.
   Remove one; the other must still open. Re-running an already installed version must refuse to
   overwrite it.

For the existing Urd Hyper-V guest, see the [private trial handoff](private-windows-trial-handoff.md#local-vm-fallback).
