# Build, package and qualify releases

The portable release workflow publishes public GitHub prereleases. A prerelease is a preview, not a supported desktop release. Windows x64, Ubuntu Desktop x64 and Apple Silicon macOS are qualification targets; cross-publishing does not establish native support. Publishing, signing, installing, activating against real data and transferring an artifact are separate decisions.

**Deferred desktop integration:** keep release packages portable. Consider offering OS-native app registration and desktop shortcuts as optional steps in Urd setup.

## Profiles and activation

The runnable app, editable source, generated builds and durable profile are separate. Normal launches from every copy use the same per-user profile:

- Windows: `%LOCALAPPDATA%\Urd\profile`
- Linux: `${XDG_DATA_HOME:-$HOME/.local/share}/urd/profile`
- macOS: `$HOME/Library/Application Support/Urd/profile`

A copy's `data/` is ignored; no command imports, migrates or merges it. Use `--isolated-profile` for a fresh temporary profile on each invocation, or `--data-root <absolute-path>` to choose or reuse a test profile. These options cannot be combined. Never launch a test against real data; use an owned synthetic profile and local provider stub.

Only one host may own a profile at a time. Different builds may use it sequentially within the supported schema range: stop the current build before switching. Do not stop the server hosting your conversation; hand the stop and staged activation to its user. Uninstall must not remove edits or profile data. See [source tracking](customization.md) for recovering and carrying edits.

## Build and package editable source

Use the editable source in a writable copy, not generated `app/`, `custom/` or `staged/` files. Builds and packages resolve pinned tools, fetching missing tools into a per-user cache; cold builds require network access. Do not install global tools or change pins just to build. Packages capture current source, including uncommitted edits, and build from that capture. Review source for secrets before sharing; packages must exclude profiles, credentials, logs, previous packages and caches.

| Goal | Windows x64 | Linux x64 / Apple Silicon macOS |
| --- | --- | --- |
| Stage | `Build.cmd` writes `staged/` and matching `staged/snapshot/` | `./Build.sh` prints a new runnable folder under `builds/` |
| Package | `Package.cmd` writes a ZIP under `builds/` | `./Package.sh` writes a `.tar.gz` under `builds/` |

Package rebuilds from current source, not the last stage; it does not require a prior Build. Windows commands run unattended and log each run under `builds/logs/`. Use the path printed by that run. The Windows package bundles `app/vscode/urd.vsix` but does not install it into VS Code.

### Windows trial

Extract a ZIP into a writable folder and launch `Start.exe`. Normal launch opens the browser and uses the per-user profile; repeat launch reopens the same copy. For an isolated trial pass `--isolated-profile` or `--data-root <absolute-path>`; check the selected profile's `server.log` on startup failure. The launcher prefers installed Git for Windows, otherwise it attempts to provision pinned PortableGit in the per-user cache. Ordinary launch does not fetch build tools or the browser automation dependency.

Edit `source/`, run `Build.cmd`, then launch `staged\Start.exe` directly. Use `--isolated-profile` for a fresh test profile or `--data-root <absolute-path>` to reuse one. Stop any other host using the chosen profile before switching to the stage. Neither building nor launching a stage changes the root `Start.exe`, `app/` or any legacy `custom/` build.

Replacing a stage requires a local fixed NTFS volume. `Build.cmd` refuses to replace a running stage. If promotion wins a race with a launch, retry the launch after Build finishes. Older stages with the standard layout use the same safety checks. If Build reports an unrecognized stage, stop it and move the entire `staged/` folder aside yourself, then rebuild. If a failed promotion reports a `staged-previous-*` folder, keep it for recovery; Build did not restore it automatically.

`Package.cmd` makes a fresh ZIP from the edits. To return to or stop a running copy use tray **Open Urd** or **Stop Urd**; closing the browser or VS Code does not stop it.

On Windows with stable desktop VS Code, tray **Open in VS Code** installs the bundled VSIX if `urd.urd` is absent and opens the sidebar. Repeat opens do not replace an installed extension. The tray handoff is available only with the normal profile, not an isolated `--data-root` host. Approve a Urd URI prompt only after invoking the tray action. Sidebar **Choose Copy** selects a trusted folder containing `Start.exe`; **Open** starts or reuses it. Chats belong to the shared profile, not the editor or selected copy. For editor trials use disposable VS Code user-data **and** extensions directories on every invocation; test an actual tray click only in a disposable Windows account or VM.

### Unix trial

Run `./Package.sh`, extract the tarball in a writable folder, and run `./Start.sh --isolated-profile` from the extraction. Keep the terminal open; Ctrl+C stops the backend. For headless use `./Start.sh --no-open --isolated-profile` and open the printed loopback address on that host. Use `--data-root <absolute-path>` instead of `--isolated-profile` to reuse a test profile. Launch requires no SDK, Node, npm, Git or `sudo`.

Edit extracted `source/` and run `./Build.sh`; start `Start.sh` in the newly printed folder with an isolated profile. To share the edits run `./Package.sh` in the copy containing them. Normal launches share the per-user profile and require stopping the previous host first. Linux uses a foreground launcher, with no desktop registration.

A historical Apple Silicon smoke run on macOS 15 covered native packaging, headless
startup and serving the UI, not desktop launch, signing or edit/stage. That result
does not qualify the current candidate. Run the native smoke check on the exact new
release artifact.

On Fedora 45 with only OpenSSL 4 installed, the bundled Git build helper can crash while
seeding the editable repository. Install Fedora's `openssl3-libs` compatibility package from
its signed repositories before running Build or Package. This is a build prerequisite, not
needed to launch the existing portable app on Fedora 45. Leave system OpenSSL in place.

## Build a maintainer release set

From a clean Git checkout on Windows, Linux or macOS:

```sh
node scripts/package.mjs --all --version 0.1.0
```

Replace `--all` with `--target win-x64`, `--target linux-x64` or `--target osx-arm64` for one target. Omit `--version` to name artifacts with the short commit ID; it does not change app or installer versions. Use the Node and npm versions in `source/ui/package.json`, the SDK in `source/global.json`, Git and `tar` on the builder. A cold restore needs network access and several GiB; prefer a local temporary filesystem. PowerShell, Docker, target machines and signing credentials are not required.

The command captures the selected Git commit, not local edits or ignored files, builds the UI once and cross-publishes targets sequentially. Archives, `SHA256SUMS` and `REVISION` go under `builds/releases/<version-or-commit>/`. A failed target leaves no partial release set, and an existing set is never overwritten. Inspect a reported `.lock` directory before removing it after an interrupted run. Native launch checks, signing, installer creation and upload are separate. Use the native Build or Package commands instead for uncommitted edits.

### Publish a portable preview

In GitHub Actions, select **Portable release → Run workflow**, choose `main`, and enter a new version such as `0.1.0-preview.1` (without `v`). Alternatively, push a `v<version>` tag pointing at the intended commit. **Either trigger publishes** when all checks pass; merges to `main` do not release anything. Do not use both triggers for the same version.

The workflow runs source tests and packaging in separate clean checkouts of the same commit. It transfers the resulting release set to hosted Linux x64, Windows x64 and Apple Silicon macOS runners. Each checks its archive digest, extracts to a fresh directory and probes a running host using an owned test profile. Unix exercises `Start.sh`; Windows starts `app/Urd.Server.exe` directly so the check owns its process. It does not exercise the detached `Start.exe` launcher. All three native checks and the source tests must pass. Only the final job has release write access. It publishes the tested files, `SHA256SUMS` and `REVISION` to a versioned GitHub prerelease, without rebuilding. This does not publish a VS Code extension, installer or stable release.

The stages can also be run independently; the first three need no GitHub credentials:

| Stage | Command |
| --- | --- |
| Source tests and release fixtures (Linux) | `bash scripts/test-release.sh` |
| Build all archives (clean checkout, pinned tools) | `node scripts/package.mjs --all --version 0.1.0-preview.1` |
| Smoke-test one native archive (matching desktop OS/architecture) | `node scripts/smoke-release.mjs builds/releases/0.1.0-preview.1` |
| Publish a **previously tested** release set (authenticated GitHub CLI, matching checkout) | `node scripts/publish-release.mjs builds/releases/0.1.0-preview.1` |

If a test fails, fix the failure rather than bypassing it. If publication fails, check the GitHub tag, draft and public release before retrying; use the original run's artifacts and never replace public assets or move an existing tag. For changed bytes, choose a new version. Hosted checks do not qualify a clean Windows desktop, browser opening, Gatekeeper, the editor sidebar, or an upgrade. See [release qualification gates](#release-qualification-gates) for those separate checks.

## VS Code distribution

**Decided, not implemented:** publish a thin VS Code extension that launches the same Urd build as the standalone download. Build Urd once per OS and architecture. Publish the portable archives, `SHA256SUMS` and `REVISION` under one versioned GitHub Release. Do not build a second Urd binary or a separate VSIX for each platform. The current private Windows VSIX can already launch a copy selected with **Choose Copy**; it does not download one.

Generate a manifest for the VSIX from the release set. List the exact GitHub download URL, SHA-256 and byte size for each qualified OS and architecture. The extension selects the entry for the local desktop, not for an SSH, WSL or container workspace. Use the version pinned in the VSIX, not GitHub's `latest` endpoint: the extension and runtime should be tested together. Moving Marketplace users to a new Urd version requires one small VSIX update, not a repack of the platform archives. Independent runtime updates would need a separate decision about a signed release channel and compatibility.

On the first sidebar open, the extension downloads the matching archive with progress and **Cancel**. Keep this in the extension's existing Node.js code; no separate runner or system toolchain. Verify the archived bytes before extraction, and make an install available only after it is complete. Cache it by version, separate from the [durable profile](#profiles-and-activation). Reopen without downloading again. The launcher uses `--no-open`, so Urd shows its normal setup or existing chats in the sidebar rather than opening a browser window. On failure, offer **Try again** and **Choose Copy**; the latter also remains available for custom builds.

Start with Windows x64. On a clean Windows 11 x64 machine with no Urd installed, test the exact VSIX and matching archive: first open with no manual setup or browser window, a test chat, recovery from an interrupted download, and reopening with the download host unavailable. Reuse the profile without starting a second host against it. Measure time from opening the sidebar to a usable Urd screen before optimizing package size. Linux x64 and Apple Silicon sidebar support is deferred until the equivalent native flows are qualified; the standalone macOS smoke test does not cover the sidebar.

For sizing only, a historical local release set had the following sizes (decimal MB). These are portable archives, including editable source, not measurements of the current candidate:

| Platform | Download | Extracted files |
| --- | ---: | ---: |
| Windows x64 | 194.8 MB | 485.5 MB |
| Linux x64 | 146.1 MB | 363.8 MB |
| Apple Silicon macOS | 139.8 MB | 370.6 MB |

The thin Windows VSIX was 32 KB. A 195 MB transfer at 100 Mbps takes about 16 seconds before extraction and launch; that is not a measured first-open time. Use the generated byte size for each release rather than hard-coding these measurements.

## Windows installer trial

The private unsigned x64 installer runs per-user without elevation. Each version installs under `%LOCALAPPDATA%\Programs\Urd\<version>`, with its own source, Start entry and Installed apps registration. An optional, initially unchecked task creates a desktop shortcut. Setup neither starts a backend nor changes a portable copy or shared tool cache. Normal launches still share the per-user profile.

Setup refuses to overwrite an installed release or take over an unrelated folder. Stop the copy before uninstalling. Uninstall removes that release's runtime, shortcuts and registration, but preserves source, scripts, Git history, custom builds and profile. Reinstalling the same installer restores runtime without reseeding source, including intentional deletions. `.urd-install` identifies the original ZIP by SHA-256; a rebuilt ZIP may differ, so give a different release a different version. This is side-by-side installation, not an in-place updater.

On a Windows builder with [Inno Setup](https://jrsoftware.org/isinfo.php) **7.1.1 x64**, first create a ZIP using `Package.cmd` from a fixed snapshot or select an already qualified ZIP. Do not use an installed directory or active profile as input:

```powershell
.\scripts\windows-installer.ps1 -Package 'C:\releases\Urd-win-x64-example.zip' `
  -Version '0.1.0-trial.1' -Compiler 'C:\tools\Inno Setup\ISCC.exe'
```

The builder uses the pinned .NET SDK to regenerate and verify the local Git baseline from the ZIP, not its Git config, hooks or history. The target needs no Git, SDK or network to install that baseline. The script writes `builds/Urd-<version>-windows-x64-setup.exe` without overwriting an existing output. App AGPL source comes from the ZIP, not another working-tree build; retain ZIP and installer hashes together.

## Release qualification gates

Choose one integrated fixed revision, not a shared tree while others edit it. Record the candidate, artifact and checksum; recheck affected gates after rebuilding. Verify distribution obligations and that editable source, additions and deletions match the runtime, with required manifests, locks, scripts, notices and licenses. Explicitly distinguish blocking gaps from deferred features. Recheck subagent cleanup after unconfirmed process cleanup: Stop and shutdown must account for owned work even when cleanup fails.

- **Windows portable desktop:** on clean Windows 11 x64 as a standard user, with no Git, .NET, Node or Urd cache, extract to a writable path with spaces. Test first-run PortableGit provisioning, default-browser opening, repeat launch, tray Open/Stop and restart; repeat with installed Git and confirm reuse. Record warnings, whether the ZIP was marked as downloaded, timing, account and Windows version. Do not change security settings. A clean guest's default profile may be synthetic; elsewhere use a fresh absolute `--data-root`. Exercise sessions and tools with a local provider stub, including closing and reopening the browser while work continues.
- **Edit and share:** make a visible source edit, confirm Build leaves the running app unchanged, then stop that host and launch `staged\Start.exe` on Windows or the new printed build on Unix. Verify tray and profile continuity. Package and extract separately, verify matching source and behavior and no profile, and rebuild without the original checkout. Verify sequential builds preserve the profile within the supported schema range. Build output integrity alone is not a launch test.
- **Windows installer:** in a disposable native Windows guest, verify default setup has no UAC prompt or desktop shortcut, registers Start and Installed apps, and launches/reopens. Check `git status --short`, `git branch --show-current` (`custom`) and `git remote -v` (empty). Commit an edit, delete another file and create synthetic data; uninstall and reinstall the same installer with the desktop option, verifying source, deletion, history and data survive. Install a different version alongside it, verify distinct links and registrations, remove one and confirm the other works; an already installed version must refuse overwrite. Record reputation warnings and download marking. Wine inspection is not a native Windows desktop, UAC or SmartScreen test.
- **Native Linux and macOS:** qualify install, edit, stage and side-by-side use on native targets before claiming support. On Ubuntu 24.04 Desktop, default AppArmor policy can block the bundled Chromium's user namespaces even when Urd launches in the system browser. Run the [packaged browser acceptance check](../development/testing.md#packaged-linux-browser-acceptance) on unchanged OS policy. A sandbox refusal fails that browser check; do not disable AppArmor or Chromium sandboxing to pass it. Qualify successful rendered web reading separately. Headless Linux does not qualify desktop integration or browser opening. Apple Silicon cross-publish does not qualify native tooling, launch or edit/stage. Unix installed locations are not yet implemented.
- **Performance and verification:** run the [local verification suite](../development/testing.md#verification) and refresh the schema-bound [transcript diagnostic](../development/ui.md#toolchain-and-checks) against the candidate. Record revision, hardware, browser, fixture and method; test ordinary and long histories, large Markdown/tool results and images, repeated switches and active streaming. Separate warm, derived-cold and first-formatting views; report distributions, worst cases and unmeasured targets. Aim for keystroke paint around 16 ms, backend-to-visible text within 100 ms, usable warm tabs within 33 ms and derived-cold tabs within 100 ms, and no streaming or scrolling main-thread task over 50 ms. Identify paint proxies. Check idle work against the approximately 30-second heartbeat allowance, contention with model/tool execution, and browser/backend CPU and memory before, during and after heavy cycles. Agree a practical memory budget from measurements rather than silently changing targets.
- **Durability and publication:** [schema 36](../../AGENTS.md) is the durable-data baseline; once a newer schema exists, qualify upgrades from 36 and failed-upgrade recovery using owned profiles. Verify install, uninstall and reinstall preserve synthetic chats, attachments, settings and sign-ins. Review target, prerequisites, artifact hashes, build/customize and performance results, limitations, channel and Windows signing/reputation expectations with the owner. Publishing is a separate decision; public update delivery remains open.

### Windows test environment

A Windows guest or Sandbox is sufficient; a second physical PC is not required.
For a headless check, from PowerShell 5.1 in the extraction use
`& '.\Start.exe' --no-open --no-tray --data-root $profile` with a fresh absolute temporary
`$profile`, then check `/health`, `/`, repeat origin and PID, and cache on the target.
Use a fresh profile or guest checkpoint for the desktop first-run test if this warmed the cache.
SSH can transfer or run headless checks, but cannot qualify Explorer warnings, automatic browser
opening or tray behavior; use an interactive desktop.

Transfer only the ZIP over an approved private channel and compare
`Get-FileHash -Algorithm SHA256` on both sides. Do not transfer worktrees, credentials or personal
profiles, expose the test server on the LAN, or stop unrelated workloads.

The existing maintainer trial VM's disk and provisioning records are in-use Hyper-V
storage until the VM is explicitly moved or retired. Locate them from the VM's local
configuration, not from a historical workspace path. Do not rerun provisioning against its existing disk or transfer its local
helper credential or VM disk.
