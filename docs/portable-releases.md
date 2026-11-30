# Portable release trials

The first release workflow is the same on Windows x64, Ubuntu Desktop x64 and Apple Silicon macOS:
run a downloaded copy, edit its included source, build without disturbing the running app, then
try or share the result. These are qualification targets, not three supported releases.

| | Installed app experience (target) | Portable trial |
| --- | --- | --- |
| Windows | Start menu, Installed apps/uninstall and optional desktop shortcut. | Extract ZIP and run `Start.exe`, or use the [per-user installer trial](windows-installer.md). |
| macOS | Applications, Finder/Spotlight; users can keep Urd in the Dock. Edits must not modify a signed `.app`. | Native arm64 build recipe; no signed app or macOS launch qualification yet. |
| Linux | Application menu and normal uninstall on the supported desktop; no desktop required to serve the web UI. | Native glibc x64 build recipe; foreground launcher, no desktop registration. |

The runnable app, the user's editable source, generated builds and durable profiles are separate concerns.
Normal launches from every copy share one per-user profile: `%LOCALAPPDATA%\Urd\profile` on Windows,
`${XDG_DATA_HOME:-$HOME/.local/share}/urd/profile` on Linux, and
`$HOME/Library/Application Support/Urd/profile` on macOS. A copy's own `data/` directory is ignored;
no command migrates, imports or merges it. For an isolated test, `--isolated-profile` creates a fresh
temporary profile. Callers that need to choose or reuse the test directory can instead pass its absolute
path through `--data-root`. Never launch a test without one of these options.

Each `--isolated-profile` invocation gets a different profile, so use an explicit `--data-root` when a
test needs to stop and reopen the same server. The two options cannot be combined. On Windows,
`Run Staged Build.cmd` likewise accepts `-IsolatedProfile` or `-DataRoot`.

Different builds can use the per-user profile sequentially, subject to the supported schema range.
Only one host may own it at a time; stop the current build before switching. Simultaneous independent
hosts on one profile are unsupported. An installer must not require editing a system package directory
or signed bundle, and uninstall must not remove the user's edits or profile. To review customizations
or bring commits to a newer release, use the [local source repository](source-tracking.md) that comes
in each new package. It has no configured remote. Windows setup uses a separate per-user application
folder per release. Unix installed locations are not yet implemented. The browser and VS Code sidebar
attach to the same backend.

## Build a release set

From a clean maintainer checkout, use the same command on Windows, Linux or macOS:

```sh
node scripts/package.mjs --all --version 0.1.0
```

This builds the Windows x64 ZIP, Linux x64 tarball and Apple Silicon macOS tarball. To build
only one, replace `--all` with `--target win-x64`, `--target linux-x64` or `--target osx-arm64`.
`--version` names the artifacts; omit it to use the short commit ID. It does not edit app or
installer versions. Use the Node and npm versions in `source/ui/package.json`, the .NET SDK
in `source/global.json`, Git and `tar`. Have these on the build host; a cold dependency restore
requires network access. Allow several GiB for dependencies, temporary builds and archives;
use a local filesystem for the temporary build directory if possible. The packaging command
does not require PowerShell, Docker, target machines or signing credentials.

The command captures the selected Git commit (not ignored files or local edits), builds the UI
once, then cross-publishes and archives each target in turn. Look in `builds/releases/<version-or-commit>/`
for the archives, `SHA256SUMS` and `REVISION`. A failed target does not leave a partial release set;
an existing set is never overwritten. After an interrupted run, inspect any reported `.lock`
directory before removing it. This only creates local artifacts. Native launch checks, signing,
the optional [Windows installer](windows-installer.md), and uploading are separate steps.

Use `Build.cmd` / `Build.sh` to try **uncommitted edits** or `Package.cmd` / `Package.sh` to
share that edited native copy. They intentionally don't require a clean maintainer checkout.

## Try the Unix portable workflow

1. On Linux x64 or Apple Silicon macOS, run `./Package.sh` from a source copy. This creates a
   `.tar.gz` under `builds/`. The app is published with its .NET runtime. Packaging captures the
   editable source first and builds from that capture, not from the live checkout.
2. Extract the archive in a **writable** folder. Run `./Start.sh` from the extracted copy. Keep the
   terminal open; Ctrl+C stops the backend. For a headless host use `./Start.sh --no-open` and open
   the printed loopback address on that host. No SDK, Node, npm, Git or `sudo` is needed to start it.
3. Edit the extracted `source/` (for a visible test, change the title in `source/ui/index.html`).
   Run `./Build.sh`. Build and Package reuse the pinned tools if available or fetch them into the
   user's cache. A cold build requires internet access. SDK/tool caches aren't part of the package.
4. Stop the old backend, then open the newly printed folder under `builds/` and run **its** `Start.sh`.
   The staged folder has the built app and matching editable source. It uses the same per-user profile
   as other normal launches; its own `data/` is ignored. For a one-off isolated trial, pass
   `--isolated-profile`; to choose or reuse the temporary profile, pass `--data-root` instead. To share
   edits, run `./Package.sh` from the copy containing them, not from another checkout.

## Qualification so far

- **Release set built on Ubuntu 24.04 x64:** one `--all` run from a clean, disposable commit
  produced three archives with matching checksums and source revision. The Windows ZIP contained
  the x64 launcher, server, `fd`, Playwright Node and VSIX. Regenerating its source baseline on
  Windows matched the packaged Git commit. The Windows server reached its argument parser
  without opening a profile. The Unix tarballs contained the expected Linux x64 and macOS ARM64
  server binaries, executable modes and editable Git index. This checks package creation, not
  native runtime qualification. The full `--all` build was verified on Ubuntu only.
- **Ubuntu 24.04 x64, headless container:** ordinary user, no preinstalled Git, SDK or Node. A
  cold build provisioned the pinned tools. An extracted package served `/health` and the UI, then
  rebuilt from its own edited source while still running. Both copies served their respective
  titles concurrently, used distinct SQLite files and shut down independently. No real user data
  or provider account was used. A Windows browser drove a packaged chat over loopback: Read,
  Edit and Bash completed; Stop removed the selected command's child without stopping a second chat.
- **Linux-hosted Chromium:** from an extracted Ubuntu x64 release, Urd provisioned the pinned
  browser into an empty cache as an ordinary user and reused it with the network disconnected.
  The packaged chat reached Chromium, which reported `No usable sandbox!` under the trial's
  default Docker security policy. No sandbox settings were changed. Linux navigation, click,
  rendered web reading and browser shutdown remain unqualified; repeat on sandbox-capable Ubuntu.
- **Windows x64:** the shared capture built a self-contained ZIP on the developer host. This does
  not replace the [clean Windows desktop trial](private-windows-trial-handoff.md).
- **Apple Silicon:** locked cross-publish produced the ARM64 apphost, runtime, SQLite, `fd` and
  Playwright driver. Native build-tool provisioning, launch and the edit/stage cycle are untested.
- **Default Git history:** in disposable Windows and Linux copies, a customization commit replayed
  onto a newer package, and aborting a conflicting replay left the old copy intact. Repackaging
  produced a fresh baseline without the previous copy's private commits. The private Windows ZIP
  in `builds/private-git-trial/ded91f6/` also extracted with a clean `custom` branch, one commit
  and no remote; an edited source file was restored from `urd-base` without a fetch.

These are private engineering trials. A self-contained .NET runtime still depends on supported OS
libraries. Desktop launching, app reputation/signing, lifecycle on repeated launch, full agent tools,
source control, upgrades and native installers need their own checks. A headless container can verify
the Linux artifact, **not** application-menu integration or browser opening on an Ubuntu desktop.
Cross-publishing for macOS does not substitute for running on Apple hardware.
