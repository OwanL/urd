# Build, package and qualify releases

| Goal | Action | Effect |
| --- | --- | --- |
| Try local edits | `urd build` | Creates `builds/<id>/` without switching the running build. |
| Launch a fresh trial | `./Start.sh --isolated-profile` or `Start.exe --isolated-profile` **from that folder** | Starts a separate host with a fresh temporary profile. |
| Switch a supervised host | [Settings → Builds](#build-management-and-hot-swap) | Starts a timed trial on the selected profile. Rollback isn't a full file restore. |
| Share a commit | [`urd package`](#build-a-maintainer-release-set) | Builds portable archives from clean Git source. Doesn't upload or activate them. |
| Publish | [Portable release](#publish-a-portable-release) | Publishes tested artifacts to GitHub. Requires a separate decision. |

Prereleases are previews. Windows x64, Ubuntu Desktop x64 and Apple Silicon macOS are
qualification targets, not claims of native acceptance. Keep packages portable; OS-native
app registration and desktop shortcuts are deferred.

## Profiles and activation

The runnable app, editable source, generated builds and durable profile are separate. Normal launches from every copy use the same per-user profile:

- Windows: `%LOCALAPPDATA%\Urd\profile`
- Linux: `$XDG_DATA_HOME/urd/profile` if `XDG_DATA_HOME` is absolute; otherwise `$HOME/.local/share/urd/profile`.
- macOS: `$HOME/Library/Application Support/Urd/profile`

A copy's `data/` is ignored; no command imports, migrates or merges it. Use `--isolated-profile` for a fresh temporary profile on each invocation, or `--data-root <absolute-path>` to choose or reuse a test profile. These options cannot be combined. Never launch a test against real data; use an owned synthetic profile and local provider stub.

Only one host may own a profile at a time. Different builds may use it sequentially within the supported schema range: stop the current build before starting another directly, or use the standalone host for a supervised switch. Do not stop the server hosting your conversation; hand the stop or switch to its user. Uninstall must not remove edits or profile data. See [source tracking](customization.md) for recovering and carrying edits.

## Build and package editable source

Edit the writable source tree, not generated `app/` or `builds/<id>/` files. Run checkout
commands there or pass `--source <directory>`. If there is no CLI yet, bootstrap a build
with `bash scripts/build.sh` or `scripts\build.cmd`. Builds and packages fetch missing
pinned tools into a per-user cache. Don't install global tools or change pins just to build.
Review source for secrets before sharing.

A default-profile launch through `Start.exe`, `Start.sh` or `Host.* --standalone` registers
`urd` on PATH when needed. The serving build becomes the command target after readiness,
not after staging. Explicit `--data-root`, isolated and managed-service launches skip
permanent setup. `URD_SKIP_CLI_SETUP=1` opts out for one launch. `urd remove` removes the
owned command, not data. See [setup and repair](../development/server.md#command-setup).

Linux x64 builds and packages made on Linux x64 include `app/Urd.ShellSupervisor`, a Native AOT
executable for Bash calls. The build downloads a checksum-pinned Zig toolchain and extracts it
with `tar` and `xz` into the user's Urd tools cache. No system compiler or administrator access
is required. Neither Zig nor the .NET SDK is needed to run the package. Linux packages built on
Windows or macOS use the managed supervisor instead; Native AOT requires a Linux build host.
A failed native build on Linux stops packaging rather than silently shipping a slower build.
Both supervisors require the `pidfd_open` and `pidfd_send_signal` functions from glibc 2.36 or newer.

### Windows trial

Extract to a writable directory and launch `Start.exe --isolated-profile`. Use the same
option with `builds\<id>\Start.exe` after a build. Each build has its own immutable launcher;
there is no `staged/` promotion. For a normal launch omit the flag. Reopening the same copy
reuses its running host. Check the selected profile's `server.log` on failure. The launcher
prefers installed Git for Windows or provisions pinned PortableGit in the user cache. Use
tray **Open Urd** or **Stop Urd**; closing a client doesn't stop the host.

The package includes `app/vscode/urd.vsix`. With stable desktop VS Code, tray **Open in VS Code**
installs the extension if `urd.urd` is absent, then opens the sidebar. It doesn't replace
an installed extension. Tray handoff requires the normal profile. Approve a Urd URI prompt
only after invoking it. Sidebar **Choose Copy** selects a trusted folder with `Start.exe`;
**Open** launches or reuses it. Keep `Start.exe --no-open` stdout limited to the loopback
origin for [the sidebar launcher](../../source/vscode/launcher.js). Test with disposable
VS Code user-data **and** extensions directories; test tray handoff in a disposable account or VM.

### Unix trial

Extract to a writable directory. From the extraction or a built `builds/<id>/` folder, run
`./Start.sh --isolated-profile`. For headless use add `--no-open` and open the printed
loopback address on the host. No SDK, system Node, npm, Git or `sudo` is required to launch.
Keep the terminal open: [Start.sh](../../Start.sh) runs the server in the foreground and
Ctrl+C stops it.

### Build management and hot-swap

Run `urd build` once from the source root. The host needs its `builds/<id>/` tree; it
cannot adopt an already running server. Use the original manager for a managed service.
For an owned test profile, run one of these from the root, replacing the example absolute
path. Omit `--data-root` only for an intentional default-profile launch.

```sh
./Host.sh --standalone --data-root /absolute/path/to/test-profile
```

```powershell
powershell.exe -NoProfile -File .\Host.ps1 --standalone --data-root C:\path\to\test-profile
```

[Host.sh](../../Host.sh) and [Host.ps1](../../Host.ps1) default to port `8765` and the
per-user profile. `--standalone` means interactive, unmanaged hosting. Both accept
`--port`, `--builds-root`, `--source-root`, `--state-file`, `--no-tray`, `--git-bash`,
`--startup-timeout-seconds` (45 by default) and `--trial-timeout-seconds` (180 by default).
Paths must be absolute.

In host state, `currentBuildId` selects a build **before** startup. `currentBuildReadyAtUtc`
records the host observing `urd-ready`; it clears before the next ordinary launch. Keep
promotes a trial's own readiness time. Neither field verifies the files on disk or identifies
who controls a stopped profile.

Use **Settings → Builds** to try a build. The host checkpoints the database and browser-cookie
sidecar before starting the candidate. Choose **Keep** before the trial expires or roll back
in Settings. A failed or unconfirmed trial rolls back to the previously confirmed build.
[Rollback](../../source/hosting/server/build-management/BuildHostRestore.cs) restores the
[database and cookie pair](../features/profile-secrets.md#migration-and-recovery-limits),
not deleted images or files modified by tools. **Avoid closing chats during an unconfirmed
trial**: the restored database can reference image files that the trial deleted.

The CLI does not start, stop or switch builds. Reopen a portable copy through its launcher.
Use the service manager for managed profiles. A clean supervisor exit doesn't prove the
child drained or an active trial rolled back: [BuildHost](../../source/hosting/server/build-management/BuildHost.cs)
can terminate the child after five seconds and leave recovery to the next launch. After
an interrupted trial, restart the original `Host.sh` or `Host.ps1` with the same options,
including any custom `--state-file`, before launching directly. Don't delete host state or
substitute a newer staged build.

In **Settings → Builds**, use the X next to an unused build to permanently remove its folder. The running build and the build running the supervisor are protected, and deletion is unavailable during a build or switch trial. If profiles share the builds folder, delete only builds that none of your other profiles use.

### Build prerequisite on Fedora

On Fedora 45 with only OpenSSL 4 installed, the bundled Git build helper can crash while
seeding the editable repository. Install Fedora's `openssl3-libs` compatibility package from
its signed repositories before running Build or Package. This is a build prerequisite, not
needed to launch the existing portable app on Fedora 45. Leave system OpenSSL in place.

## Build a maintainer release set

Use a clean Git checkout on Windows, Linux or macOS. Run **one** command from its root:

```sh
urd package                    # all three targets
urd package --target win-x64   # just one: win-x64, linux-x64 or osx-arm64
```

The [package script](../../scripts/package.mjs) captures the committed tree, builds the UI
once and cross-publishes targets sequentially. Use Git, `tar` and the pinned build tools.
A cold restore needs network access and several GiB. Docker, signing credentials and target
machines aren't needed. Native checks and upload are separate.

- One `vX.Y.Z` or `vX.Y.Z-<prerelease>` tag on the commit names the archives, not the app
  version. Multiple valid version tags are rejected. Untagged builds use `dev-<12-character-commit>`.
- Look in `packages/<version>/` for the archives, `SHA256SUMS` and `REVISION`. Existing packages
  aren't overwritten. A failed target leaves no partial package. Inspect a reported `.lock`
  directory before removing it after an interrupted run.

### Publish a portable release

Only publish with approval. In GitHub Actions, choose **Portable release → Run workflow**,
select the intended ref and enter a new version without `v`. A suffix such as `-preview.5`
marks a prerelease; without one the release is stable. The publish step creates the tag.
Alternatively, push `v<version>` at the intended commit. Don't do both. Merging to `main`
doesn't publish anything.

The upstream workflow tests and packages separate clean checkouts of that commit. Native
Linux x64, Windows x64 and Apple Silicon runners verify digests, extract and probe owned
profiles, check PATH and remove the command. Unix uses `Start.sh`; Windows starts
`app/Urd.Server.exe` directly and simulates launcher setup, **not** detached `Start.exe`.
Only a disposable GitHub-hosted Windows runner tests automatic registration with the default
profile. It refuses existing Urd data or registry state. Other Windows runs use a temporary
profile without changing the user PATH.
Only the final job has release write access. After source tests and all three archive checks
pass, it publishes the tested files without rebuilding. It doesn't publish a separate VSIX.

To include release notes, commit `docs/releases/v<version>.md` before tagging. The
[publisher](../../scripts/publish-release.mjs) puts that file above the generated download
table, launch instructions and unsigned-build notice. Download, checksum and README links point to the
release tag, so older releases keep their matching files and setup instructions.

After publishing, update all three direct download links in the
[README](../../README.md#download-urd) on `main`. Check each against the published assets.
GitHub's `releases/latest` shortcut skips prereleases.

The stages can also be run independently; the first three need no GitHub credentials:

| Stage | Command |
| --- | --- |
| Source tests and release fixtures (Linux) | `bash scripts/test-release.sh` |
| Build all archives (clean checkout, pinned tools) | `urd package` |
| Smoke-test one native archive (matching desktop OS/architecture) | `node scripts/smoke-release.mjs packages/0.1.0-preview.5` |
| Publish a **previously tested** package set (authenticated GitHub CLI, matching checkout) | `node scripts/publish-release.mjs packages/0.1.0-preview.5` |

Don't bypass a failing check. After a publish failure inspect the tag, draft and public release
before retrying. Reuse the original artifacts. Never replace public assets or move an existing
tag; use a new version for changed bytes. Hosted checks don't qualify desktop launch, the
sidebar, supervised switching or upgrades. See [release gates](#release-qualification-gates).

## VS Code distribution

Local builds and portable packages for Windows x64, Linux x64 and Apple Silicon macOS include
one desktop extension at `app/vscode/urd.vsix`. [Install it from the copy](../other-setups.md#vs-code)
or use Linux **Settings → General → Open in VS Code** or the [Windows tray](#windows-trial).
Choosing a copy remembers the local folder; only **Open** or a Windows tray handoff runs it.
The bundled extension does not download Urd.

On Linux the Settings action needs a graphical `Start.sh` launch with the default profile and
stable desktop VS Code. Urd looks for the system launcher under `/usr/share/code/bin` or the
standard Snap directories, not the workspace or `PATH`. It installs a missing extension but
never overwrites one. Update versions before 0.1.1 manually from `app/vscode/urd.vsix`.
The extension reads the current loopback address and copy from a private, short-lived handoff
in the user's XDG data directory. A URI alone cannot select or execute a program.

On Unix, **Open** checks the normal profile with the selected copy's `app/Urd.Server --cli status`.
It reuses a verified host even if another copy started it. If status cannot verify a host, it tries
`Start.sh --no-open` once, relying on Urd's profile locks. The detached server stays running
when VS Code closes. For a foreground server you can stop with Ctrl+C, start `./Start.sh --no-open`
in a terminal first, then use **Open** in the sidebar.

On Fedora 45 with a Btrfs home subvolume, `status` failed to verify the running profile:
`stat` and `/proc` reported different devices for the same lock inode. The browser's Settings
action still opened the running server in VS Code. This does not qualify CLI discovery or
manual sidebar reuse on that filesystem.

Test with a disposable OS account or VM, **both** temporary VS Code user-data and extensions
directories, and no existing Urd profile. Check a cold open, chat in the sidebar, a second
window, editor exit and reopen, and reuse of a terminal launch on Unix. Verify the same
origin with the bundled CLI. On Linux, also try the Settings action before manually installing
the extension. Check the editor prompt, exact origin, repeat activation without a chat reload,
and absence of the action inside the sidebar and with `--isolated-profile`. Keep the Windows
tray handoff test separate.

### Marketplace wrapper

Package a local preview with Node 22 or later and `vsce` on `PATH` (tested on Linux with
`@vscode/vsce` 4.1.1). Run this from the repository root. It does not publish anything.

```sh
node scripts/package-vscode.mjs /tmp/urd-preview.vsix
```

The [packager](../../scripts/package-vscode.mjs) stages a separate pre-release VSIX with
`urdManaged: true` in its manifest. It needs no release files. Update the extension version
in the packager for new submissions, not for each portable Urd release. Both variants own
`urd.urd`, so installing one replaces the other in a given VS Code profile. Confirm publisher
ownership and the identity before Marketplace submission.

The Marketplace variant activates on desktop startup and shows the sidebar once. It checks
`OwanL/urd` on the GitHub Releases API for the newest published release, including previews,
and selects only the local platform's archive. The extension trusts the public release metadata
from GitHub, not a checksum embedded in the VSIX. It checks the exact download URL, byte count
and SHA-256 before using system `tar` and publishes the extracted directory by rename.
The cache is under VS Code's extension global storage, keyed by digest, separate from the
normal Urd profile. Offline starts reuse the last verified copy for this platform.
Missing executables are linked from a fresh, verified extraction
without replacing files in a potentially running copy. Old copies are not deleted.
If setup fails or was previously cancelled, retry with **Try again** in the sidebar
or **Urd: Open**. If GitHub is unavailable and no complete cache exists, **Connect to
running Urd…** lets the user select a trusted local copy. The extension runs that copy’s
`Urd.Server --cli status` once for the default profile, without saving the path or starting
a server. The Windows and Linux handoffs use the running profile,
not a remembered manual folder. On macOS, use native Apple silicon VS Code and open the
sidebar from the editor. Ordinary starts reuse a verified server or launch the managed
copy with `--no-open` without registering a system command.
A newer runtime can upgrade the profile so older copies can no longer open it.

Before publication qualify all three native desktops. Check first install in a running editor,
progress and retry, interrupted extraction, simultaneous windows, an update without replacing
the running server, offline reopen after an update, a chat, editor exit and background restart,
and handoff with and without an existing extension. Confirm
one server, the expected origin and profile, no extra browser or PATH changes, and measure time
to a usable screen. See also the [extension README](../../source/vscode/marketplace/README.md).

## Release qualification gates

Use one fixed revision, not a moving checkout. Record artifact, checksum and test
environment. Recheck affected gates after rebuilding. Distinguish blocking failures
from deferred features. A passing archive smoke test isn't desktop acceptance.

### Native platforms

- **All targets:** verify launch, edit/build, CLI setup and discovery, stop, supervised
  switching, rollback and restart on the actual OS and filesystem. Include a slow child
  shutdown and interruption during a trial. Verify cleanup independently of the exit code,
  including owned subagents and processes after Stop. Check temporary tool-file permissions
  at creation and [native vault recovery](../features/profile-secrets.md#verification-scope)
  with disposable accounts.
- **Windows 11 x64:** use a clean standard account without Git, .NET, Node or cached tools.
  Extract into a writable path with spaces. Check PortableGit provisioning, default browser,
  repeat launch, tray Open/Stop and restart. Repeat with installed Git. Record timing,
  warnings and whether Windows marked the download. Don't change security settings. Verify
  a metadata-only handle doesn't prove ownership of an exclusively locked profile.
- **Ubuntu 24.04 Desktop x64:** run [packaged browser acceptance](../development/testing.md#packaged-linux-browser-acceptance)
  under stock AppArmor policy. A user-namespace refusal fails this check even if Urd opens in
  the system browser. Don't disable AppArmor or Chromium sandboxing. Qualify public rendered
  reads separately. Headless launch doesn't qualify the desktop.
- **Apple Silicon macOS:** test Gatekeeper, desktop launch and edit/build, not just
  cross-publishing. Verify the [confined profile lock](../../source/hosting/server/discovery/DarwinProfileLease.cs)
  on the target filesystem. If unavailable, profile CLI commands must fail closed even when
  the server starts.

### Editing and durability

1. On an owned profile with a local provider stub, reopen the browser while work runs.
   Verify [upgrades from schema 36 and failed-upgrade recovery](../development/backend.md#storage-and-migration).
   Sequential compatible launches must preserve synthetic chats, attachments, settings and sign-ins.
2. Make a visible source edit. Verify staging doesn't affect the running app. Launch the
   staged copy separately or use the [standalone host](#build-management-and-hot-swap) for
   a supervised switch. Check tray behavior where applicable and confirm profile continuity.
3. Commit, package and extract separately. Verify source matches the runtime, including
   additions, deletions, manifests, locks, scripts, notices and licenses. Check no profile is
   included. Rebuild without access to the original checkout.

### Performance and sign-off

Run [local verification](../development/testing.md#verification). Requalify the schema-bound
[transcript diagnostic](../development/ui.md#toolchain-and-checks) before relying on it.
Record hardware, browser, fixtures, method and paint proxies. Test long histories, large
Markdown, tool results, images, repeated switches and streaming alongside ordinary use.
Report distributions, worst cases and unmeasured targets, separating warm, derived-cold
and first-formatting views.

Targets: keystroke paint around 16 ms, backend-to-visible text within 100 ms, usable warm
and derived-cold tabs within 33 and 100 ms respectively, no streaming or scrolling main-thread
task over 50 ms. Check idle work against the roughly 30-second heartbeat allowance, contention
with model and tool execution, and CPU and memory before, during and after heavy cycles.
Agree a memory budget from measurements rather than silently weakening targets.

Review evidence, prerequisites, distribution obligations, limitations, channel and Windows
signing and reputation expectations with the owner. Publishing, signing, installing, transferring
artifacts and activating against real data require separate decisions.

### Windows test environment

A Windows guest or Sandbox is sufficient; a second physical PC is not required.
For a headless check, from PowerShell 5.1 in the extraction use
`& '.\Start.exe' --no-open --no-tray --data-root $testRoot` with a fresh absolute temporary
`$testRoot`, then check `/health`, `/`, repeat origin and PID, and cache on the target.
Use a fresh profile or guest checkpoint for the desktop first-run test if this warmed the cache.
SSH can transfer or run headless checks, but cannot qualify Explorer warnings, automatic browser
opening or tray behavior; use an interactive desktop.

Transfer only the ZIP over an approved private channel and compare
`Get-FileHash -Algorithm SHA256` on both sides. Do not transfer worktrees, credentials or personal
profiles, expose the test server on the LAN, or stop unrelated workloads.
