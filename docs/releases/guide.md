# Build, package and qualify releases

The portable release workflow publishes public GitHub releases. Prereleases are previews, not supported desktop releases. Windows x64, Ubuntu Desktop x64 and Apple Silicon macOS are qualification targets; cross-publishing does not establish native support. Publishing, signing, installing, activating against real data and transferring an artifact are separate decisions.

**Deferred desktop integration:** keep release packages portable. Consider offering OS-native app registration and desktop shortcuts as optional steps in Urd setup.

## Profiles and activation

The runnable app, editable source, generated builds and durable profile are separate. Normal launches from every copy use the same per-user profile:

- Windows: `%LOCALAPPDATA%\Urd\profile`
- Linux: `$XDG_DATA_HOME/urd/profile` if `XDG_DATA_HOME` is absolute; otherwise `$HOME/.local/share/urd/profile`.
- macOS: `$HOME/Library/Application Support/Urd/profile`

A copy's `data/` is ignored; no command imports, migrates or merges it. Use `--isolated-profile` for a fresh temporary profile on each invocation, or `--data-root <absolute-path>` to choose or reuse a test profile. These options cannot be combined. Never launch a test against real data; use an owned synthetic profile and local provider stub.

Only one host may own a profile at a time. Different builds may use it sequentially within the supported schema range: stop the current build before starting another directly, or use the standalone host for a supervised switch. Do not stop the server hosting your conversation; hand the stop or switch to its user. Uninstall must not remove edits or profile data. See [source tracking](customization.md) for recovering and carrying edits.

## Build and package editable source

Use the editable source in a writable copy, not generated `app/` or `builds/<id>/` files. Builds and packages resolve pinned tools, fetching missing tools into a per-user cache; cold builds require network access. Do not install global tools or change pins just to build. Review source for secrets before sharing.

A default-profile normal launch through `Start.exe`, `Start.sh` or source-root `Host.* --standalone` registers `urd` on the user's PATH when needed; after readiness, the command targets that running build. Explicit `--data-root`, isolated and managed-service launches skip permanent setup. `urd build` never changes the running build or command target. See [setup and repair](../development/server.md#command-setup) for supported shells, PATH behavior and opt-outs. A source checkout can build the first CLI-capable server with `bash scripts/build.sh` or `scripts\build.cmd`.

- `urd build` creates a new runnable, immutable folder under `builds/<id>` on every platform. Windows builds include their own `Start.exe`; it is in `builds/<id>`, not a mutable `staged/` folder. Building does not activate the result or retarget `urd`.
- `urd package` builds archives from a clean local commit, not from a previous build. No prior build or remote is required. See [package options](#build-a-maintainer-release-set).

Linux x64 builds and packages made on Linux x64 include `app/Urd.ShellSupervisor`, a Native AOT
executable for Bash calls. The build downloads a checksum-pinned Zig toolchain and extracts it
with `tar` and `xz` into the user's Urd tools cache. No system compiler or administrator access
is required. Neither Zig nor the .NET SDK is needed to run the package. Linux packages built on
Windows or macOS use the managed supervisor instead; Native AOT requires a Linux build host.
A failed native build on Linux stops packaging rather than silently shipping a slower build.
Both supervisors require the `pidfd_open` and `pidfd_send_signal` functions from glibc 2.36 or newer.

The Windows package bundles `app/vscode/urd.vsix` but does not install it into VS Code.

### Windows trial

Extract a ZIP into a writable folder and launch `Start.exe`. Normal launch opens the browser and uses the per-user profile; repeat launch reopens the same copy. For an isolated trial pass `--isolated-profile` or `--data-root <absolute-path>`; check the selected profile's `server.log` on startup failure. The launcher prefers installed Git for Windows, otherwise it attempts to provision pinned PortableGit in the per-user cache. Ordinary launch does not fetch build tools or the browser automation dependency.

Edit `source/`, run `urd build`, then launch the printed `builds\<id>\Start.exe`. This does not replace the root `Start.exe` or any existing build. Use `--isolated-profile` for a fresh test profile or `--data-root <absolute-path>` to reuse one. Stop another host using the chosen profile before launching a second build against it; for an in-place profile switch, use the standalone host below.

Commit your edits and run `urd package --target win-x64` for a ZIP. To return to or stop a running copy use tray **Open Urd** or **Stop Urd**; closing the browser or VS Code does not stop it.

The private Windows installer trial has ended. New releases use portable ZIPs. To remove an existing trial copy, stop it first, then use Windows Installed apps. Uninstall preserves editable source and the shared profile.

On Windows with stable desktop VS Code, tray **Open in VS Code** installs the bundled VSIX if `urd.urd` is absent and opens the sidebar. Repeat opens do not replace an installed extension. The tray handoff is available only with the normal profile, not an isolated `--data-root` host. Approve a Urd URI prompt only after invoking the tray action. Sidebar **Choose Copy** selects a trusted folder containing `Start.exe`; **Open** starts or reuses it. Chats belong to the shared profile, not the editor or selected copy. For editor trials use disposable VS Code user-data **and** extensions directories on every invocation; test an actual tray click only in a disposable Windows account or VM.

### Unix trial

Extract the tarball in a writable folder, and run `./Start.sh --isolated-profile` from the extraction. Keep the terminal open; Ctrl+C stops the backend. For headless use `./Start.sh --no-open --isolated-profile` and open the printed loopback address on that host. Use `--data-root <absolute-path>` instead of `--isolated-profile` to reuse a test profile. Launch requires no SDK, Node, npm, Git or `sudo`.

CLI registration is available on supported targets, with platform-specific PATH setup. Isolated
and explicit-profile launches skip permanent registration. Use `URD_SKIP_CLI_SETUP=1` to skip
setup for that launch, or `urd remove` to remove the entry. See [CLI setup and repair](../development/server.md#command-setup).

Edit extracted `source/` and run `urd build`; start `./builds/<id>/Start.sh --isolated-profile` for an isolated trial, or pass an owned absolute `--data-root`. To share the edits, commit them and run `urd package` in the copy containing them. Normal launches share the per-user profile, so stop the previous host before starting another build directly.

### Build management and hot-swap

From the source/master root, run `urd build` once. Stop any server already using the profile first (use its manager for a managed service); the host cannot adopt a running process. Once it owns the profile, use the standalone host to switch builds. These are source-tree commands, not commands to run from an extracted release folder:

```sh
./Host.sh --standalone
```

On Windows, use PowerShell from the same root:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Host.ps1 --standalone
```

Both scripts select builds from the same `builds/<id>` layout and default to the user's profile on port `8765`. `--standalone` identifies an interactive, unmanaged host; it enables automatic CLI registration on a default-profile launch. `--data-root <absolute-path>` selects an owned test profile. Optional host settings include `--port`, `--builds-root`, `--source-root`, `--state-file`, `--no-tray`, `--startup-timeout-seconds` (45 by default), `--trial-timeout-seconds` (180 by default) and `--git-bash`; path values must be absolute. The host is intended to behave the same on Windows, macOS and Linux; native Windows and macOS qualification is still required before claiming those flows tested.

Use **Settings → Builds** to try a build. The host backs up the profile before starting the candidate. When it is ready, that running build owns the `urd` command; staging alone never switches it. Choose **Keep** before the trial expires or roll back in Settings. A failed or unconfirmed trial rolls back to the previously confirmed build. Rollback restores the database and browser-cookie snapshot, not deleted chat images or files modified by tools.

The CLI does not start, stop or switch builds. Reopen a portable copy through its launcher. If a host is interrupted during a trial, run the original `Host.sh` or `Host.ps1` with the same options, including any custom `--state-file`, to recover before starting directly. Do not delete host state or substitute a newer staged build. Use the service manager for managed profiles.

In **Settings → Builds**, use the X next to an unused build to permanently remove its folder. The running build and the build running the supervisor are protected, and deletion is unavailable during a build or switch trial. If profiles share the builds folder, delete only builds that none of your other profiles use.

A historical Apple Silicon smoke run on macOS 15 covered native packaging, headless
startup and serving the UI, not desktop launch, signing or edit/stage. That result
does not qualify the current candidate. Run the native smoke check on the exact new
release artifact.

On Fedora 45 with only OpenSSL 4 installed, the bundled Git build helper can crash while
seeding the editable repository. Install Fedora's `openssl3-libs` compatibility package from
its signed repositories before running Build or Package. This is a build prerequisite, not
needed to launch the existing portable app on Fedora 45. Leave system OpenSSL in place.

## Build a maintainer release set

From a clean Git checkout on Windows, Linux or macOS, run:

```sh
urd package
urd package --target win-x64
```

Without `--target`, the command packages every supported target: Windows x64, Linux x64 and Apple Silicon macOS. Specify `--target win-x64`, `linux-x64` or `osx-arm64` to package just one. Use `--source <directory>` when running the command outside the checkout.

The checkout must be clean. A version tag on the checked-out commit names the package: `vX.Y.Z` for stable or `vX.Y.Z-<prerelease>` for preview. An untagged commit uses `dev-<12-character-commit>`; multiple valid version tags on the same commit are rejected. The version labels the archives and does not change the app version. Packages, `SHA256SUMS` and `REVISION` go under `packages/<version>/`. A failed target leaves no partial package, and an existing package is never overwritten. Inspect a reported `.lock` directory before removing it after an interrupted run.

The command captures the committed Git tree, not local edits or ignored files, builds the UI once and cross-publishes targets sequentially. Use the Node and npm versions in `source/ui/package.json`, the SDK in `source/global.json`, Git and `tar` on the builder. A cold restore needs network access and several GiB; prefer a local temporary filesystem. Docker, target machines and signing credentials are not required. Native launch checks, signing and upload are separate.

### Publish a portable release

In GitHub Actions, select **Portable release → Run workflow**, choose the ref containing the intended commit and enter a new version such as `0.1.0-preview.5` (without `v`). A version with a prerelease suffix is published as a prerelease; a version without one is stable, so choose a stable version only when you intend a stable release. The workflow creates the `v<version>` tag in its publish stage, after every check passes. Alternatively, push a `v<version>` tag pointing at the intended commit to run the same checks and publish. Merges to `main` do not release anything. Do not dispatch and push a tag for the same version.

The workflow runs source tests and packaging in separate clean checkouts of the same commit. It transfers the resulting package set to hosted Linux x64, Windows x64 and Apple Silicon macOS runners. Each checks its archive digest, extracts to a fresh directory and probes a running host using an owned test profile. Unix exercises `Start.sh`; Windows starts `app/Urd.Server.exe` directly so the check owns its process. It simulates the Windows launcher’s setup request rather than testing the detached `Start.exe` launch. The runners check PATH lookup and removal. These smoke checks do not qualify hot-swap or standalone `Host.ps1`/`Host.sh` behavior. All three archive checks and the source tests must pass. Only the final job has release write access. It creates the release tag when needed, then publishes the tested files, `SHA256SUMS` and `REVISION` without rebuilding. This does not publish a VS Code extension.

The stages can also be run independently; the first three need no GitHub credentials:

| Stage | Command |
| --- | --- |
| Source tests and release fixtures (Linux) | `bash scripts/test-release.sh` |
| Build all archives (clean checkout, pinned tools) | `urd package` |
| Smoke-test one native archive (matching desktop OS/architecture) | `node scripts/smoke-release.mjs packages/0.1.0-preview.5` |
| Publish a **previously tested** package set (authenticated GitHub CLI, matching checkout) | `node scripts/publish-release.mjs packages/0.1.0-preview.5` |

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

## Release qualification gates

Choose one integrated fixed revision, not a shared tree while others edit it. Record the candidate, artifact and checksum; recheck affected gates after rebuilding. Verify distribution obligations and that editable source, additions and deletions match the runtime, with required manifests, locks, scripts, notices and licenses. Explicitly distinguish blocking gaps from deferred features. Recheck subagent cleanup after unconfirmed process cleanup: Stop and shutdown must account for owned work even when cleanup fails.

- **Windows portable desktop:** on clean Windows 11 x64 as a standard user, with no Git, .NET, Node or Urd cache, extract to a writable path with spaces. Test first-run PortableGit provisioning, default-browser opening, repeat launch, tray Open/Stop and restart; repeat with installed Git and confirm reuse. Record warnings, whether the ZIP was marked as downloaded, timing, account and Windows version. Do not change security settings. A clean guest's default profile may be synthetic; elsewhere use a fresh absolute `--data-root`. Exercise sessions and tools with a local provider stub, including closing and reopening the browser while work continues.
- **Edit and share:** make a visible source edit, confirm `urd build` leaves the running app unchanged, then stop that host and launch `builds\<id>\Start.exe` on Windows or `./builds/<id>/Start.sh` on Unix with an owned test profile. For a shared-profile switch, use `Host.sh` / `Host.ps1 --standalone` instead. Verify tray and profile continuity. Commit, package and extract separately, verify matching source and behavior and no profile, and rebuild without the original checkout. Verify sequential builds preserve the profile within the supported schema range. Build output integrity alone is not a launch test.
- **Native Linux, Windows and macOS:** qualify install, edit/build, CLI setup, lifecycle and hot-swap on native targets before claiming those flows. A portable build-layout fixture does not prove native process or lock behavior. On macOS, also verify the selected filesystem can establish the confined OFD lock required by profile CLI discovery; when it cannot, CLI commands must fail closed even if the profile service starts. On Ubuntu 24.04 Desktop, default AppArmor policy can block the bundled Chromium's user namespaces even when Urd launches in the system browser. Run the [packaged browser acceptance check](../development/testing.md#packaged-linux-browser-acceptance) on unchanged OS policy. A sandbox refusal fails that browser check; do not disable AppArmor or Chromium sandboxing to pass it. Qualify successful rendered web reading separately. Headless Linux does not qualify desktop integration or browser opening. Apple Silicon cross-publish does not qualify native tooling, launch or edit/stage.
- **Performance and verification:** run the [local verification suite](../development/testing.md#verification) and refresh the schema-bound [transcript diagnostic](../development/ui.md#toolchain-and-checks) against the candidate. Record revision, hardware, browser, fixture and method; test ordinary and long histories, large Markdown/tool results and images, repeated switches and active streaming. Separate warm, derived-cold and first-formatting views; report distributions, worst cases and unmeasured targets. Aim for keystroke paint around 16 ms, backend-to-visible text within 100 ms, usable warm tabs within 33 ms and derived-cold tabs within 100 ms, and no streaming or scrolling main-thread task over 50 ms. Identify paint proxies. Check idle work against the approximately 30-second heartbeat allowance, contention with model/tool execution, and browser/backend CPU and memory before, during and after heavy cycles. Agree a practical memory budget from measurements rather than silently changing targets.
- **Durability and publication:** [schema 36](../../AGENTS.md) is the durable-data baseline; once a newer schema exists, qualify upgrades from 36 and failed-upgrade recovery using owned profiles. Verify switching between portable copies preserves synthetic chats, attachments, settings and sign-ins. Review target, prerequisites, artifact hashes, build/customize and performance results, limitations, channel and Windows signing/reputation expectations with the owner. Publishing is a separate decision; public update delivery remains open.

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
