# Private Windows trial handoff

**Paused 2026-11-20.** Keep the portable ZIP for the private Windows x64 trial. Resume on a clean Windows 11 x64 machine; the local VM is optional. This is not a public release or a decision about the public installer. The [release plan](first-windows-release-plan.md) still owns the wider qualification and publishing gates.

## Candidate

- Source: the original PortableGit extraction-fix snapshot. Its revision is omitted; this trial does not qualify a newer release candidate. Repeat affected checks on the exact new candidate.
- Archived local ZIP: `Urd-win-x64-20261120-120924-b274418d.zip` (174,025,421 bytes). It is Git-ignored and has not been published or uploaded.
- SHA-256: `545086BBD6A930A0EA148539159A9392BCEE30FEC9B47B3188AE0835BEC3B3EF`. Use `Get-FileHash -Algorithm SHA256` on both sides of a transfer. If the retained ZIP is gone, treat it as unavailable. Build a new candidate from a fresh, clean checkout, qualify it separately and record its new checksum; builds need not be byte-for-byte reproducible. Do not package the shared working tree.

## What was verified

| Check | Evidence |
| --- | --- |
| Package and launch | An earlier trial ZIP ran on the Windows developer host from a path containing spaces, served `/health` (204) and `/` (200), and reused the same origin on repeat launch. The later PortableGit extraction-fix ZIP was built successfully from a clean commit snapshot. |
| Customize and share | On the host, a visible edit built from the extracted copy without changing the running app. Explicit staged activation served the edit and preserved copy-local data. The new ZIP contained the edit in both source and built UI, omitted the data canary, and started with fresh data. |
| PortableGit fallback | A direct probe reproduced a success exit without Bash at the requested space-containing extraction path. The extraction fix uses the pinned SFX's default directory beside the download. The fixed helper downloaded and verified PortableGit `2.56.1.windows.1`, extracted it to an empty disposable cache containing spaces, then ran Git Bash and `git --version`. This was a helper probe on the host, not a complete no-Git launch. |
| Missing build tools | With a disposable cache and .NET/Node/npm absent from the test process's `PATH`, a cold host run populated the pinned SDK and Node/npm (10.0.404, 24.16.0, 11.13.0); a follow-up using that cache completed a staged build. This did not remove the host's installed tools or establish clean-guest timings. |
| Regression tests | 753 backend tests passed on the earlier packaging snapshot; this is not a full-suite claim for the extraction-fix snapshot. |

## Trial 3: source edit, build and package on a Windows laptop

On 2026-11-29, one new chat in the installed trial used Luna 6 to edit the HTML title in a disposable copy of the packaged baseline `d9e4c4c`. The laptop had neither pinned SDK nor Node version available. With downloads enabled and caches redirected to a separate disposable workspace, the shipped Build and Package actions both exited 0.

The private ZIP `Urd-win-x64-20261129-183407-6fc99201.zip` was 188,011,087 bytes (SHA-256 `FF17C30B63AF7D80D03D151E0A9A9D28C10F596EB1BC79035538FF1B804EE858`). The archive integrity check passed for all 3,079 entries. Both `source/ui/index.html` and `app/wwwroot/index.html` contained the edited title. An entry-name scan found no profile, database or build-cache paths. The ZIP stayed on the laptop; it was not installed, activated or launched. This qualifies the edit-to-package path, not the installer or first-launch desktop checks below.

A second laptop trial tested the unattended Windows commands from a separate laptop-trial snapshot in the same disposable source copy, reusing its isolated caches. After a different title edit, `Package.cmd` was run once with no arguments, no keystrokes and no prior Build for that edit. It exited 0. Its `builds/logs/` transcript recorded the new ZIP path. `Urd-win-x64-20261129-192302-100755e4.zip` (188,011,216 bytes, SHA-256 `97B1E51FE8543FB0669D6233E0214E220CC5F4B93B80A63D441F2F8BFE05BA29`) passed archive integrity; both HTML copies contained the edit and the entry scan found no build logs or profile paths. The previous ZIP was unchanged. This was a command-line qualification, not an Explorer launch or an update of the laptop installation.

## Windows VS Code sidebar trial

On the Windows development host, `Package.cmd` built a private ZIP from a disposable capture using local dependency caches. The package’s launcher returned its loopback address and closed its redirected output when it exited, even on a cold start with the server still running.

With stable VS Code 1.148.0 and empty, isolated user-data and extensions directories, the tray handoff code installed the packaged VSIX from disk on first use and skipped installation on repeat use. The sidebar rendered the actual setup screen in a fresh profile, then a synthetic conversation backed by a loopback model fixture after setup. A separate Chromium browser rendered the same user message and fixture reply. The sidebar and standalone API reported the same session ID; an unmarked request still returned 403. Reopening kept the iframe document and backend PID. Closing the editor left the backend healthy. No real chat, owner’s editor profile, Marketplace install or laptop update was used. These checks exercised the editor and the code called by the menu, not a human click on the Windows notification icon.

To repeat the editor check, use a freshly extracted ZIP and an empty editor profile. From a plain Windows terminal (not an integrated terminal), pass both `--user-data-dir <trial-user>` and `--extensions-dir <trial-extensions>` on **every** Code CLI invocation. Install the extracted `app/vscode/urd.vsix` by path, then use **Urd: Choose Copy** and **Urd: Open** against that extraction. The production tray opens the user's normal stable editor; test an actual tray click only in a disposable Windows account or VM. Do not click it in the owner's account as a shortcut for this check.

## Resume on a clean Windows guest or machine

A second physical PC is not required. On 2026-11-29 the current host session could not query the
Urd VM (Hyper-V access denied), Windows Sandbox's launcher was absent, and only about 1.2 GB RAM
was free. Do not infer the guest is off or stop other workloads. The [installer trial](windows-installer.md)
can be built here; native desktop qualification can wait until the existing Urd guest is available.

1. Use a clean Windows 11 x64 machine or guest with a **standard user**, a writable folder, no installed Git for Windows, no .NET or Node tools, no existing `%LOCALAPPDATA%\Urd` cache, and network access for the official tool downloads and package feeds. Transfer only the ZIP over an approved private channel such as `scp` over an already configured SSH connection, then verify the hash. Do not copy worktrees, credentials, or personal profiles. Use a synthetic profile and a local provider stub if exercising chat and tools.
2. In an interactive desktop session, use Explorer's **Extract All** to a path with spaces and double-click `Start.exe` without flags. Record any reputation or other Windows warnings as observed; if the transfer did not mark the ZIP as an internet download, report that limitation rather than treating the absence of a warning as evidence. Do not change Windows security settings for the trial. The clean guest makes `%LOCALAPPDATA%\Urd\profile` a synthetic profile; on any other machine, instead start with `--data-root` set to a fresh absolute temporary directory. Confirm first launch provisions PortableGit in the user cache, starts one loopback server and opens the default browser. Note first-launch duration and capture the selected profile's `server.log` on failures when present.
3. Confirm a second launch reopens the same copy without a second server. Close the browser and use the tray to reopen it; then use **Stop Urd**, confirm that the backend exits, and restart. Record browser and tray results separately from backend checks. Repeat installed-Git reuse on an environment that already has Git for Windows.
4. Edit the extracted `source/ui/index.html` title, run `Build.cmd` and confirm it obtains the missing build tools without changing the running app. Stop that copy, run `Run Staged Build.cmd` with the same explicit `-DataRoot` when one was used, and check that `Start.exe` reopens the edit and shared profile. Verify that the tray icon still appears: the data directory is unchanged, but Windows now sees the staged server at a different executable path. Run `Package.cmd`, extract the resulting ZIP separately, and check that the edit is in both served UI and editable source and that the package contains no profile. Stop the running build before launching another copy against that profile. Record Windows version, account type, exact ZIP hash, timings, pass/fail and any gaps.

**SSH is good for transfer and headless checks, not the desktop gate.** From PowerShell 5.1 on the target, choose a fresh absolute temporary profile and run `& '.\Start.exe' --no-open --no-tray --data-root $profile` in the extracted folder to report the loopback origin. Use that URL on the target for `/health` and `/`, repeat launch and compare the origin and PID, and check the per-user cache. Use a separate fresh profile or a VM checkpoint for the desktop first-run test if the headless pass warmed the cache. An interactive login (local, RDP or the guest console) is required for Explorer warnings, automatic browser opening, and tray Open/Stop. Stop only the test copy; do not expose Urd on the LAN for this test.

## Local VM fallback

`Urd-Clean-Windows-Trial` was created as a separate Gen 2 Hyper-V VM with Secure Boot, vTPM, a new dynamic disk and Windows 11 Enterprise Evaluation applied offline. Hyper-V refused the first boot because it could not allocate 4 GB of RAM (`0x800705AA`). The VM was left off; there is no completed OOBE or baseline checkpoint. The existing Reveal VM was not changed. If resuming locally, do not rerun provisioning against the existing disk: start only the Urd VM after freeing memory, finish Windows setup, and take a clean checkpoint before copying in Urd. The VM disk and local provisioning records remain at the location recorded in the VM's local configuration; the local helper credential and VM disk must not be transferred to the remote machine. Treat that temp folder as in-use Hyper-V storage until the VM is explicitly moved or retired.
