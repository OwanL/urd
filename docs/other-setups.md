# Other setups

## VS Code

On a Linux desktop, run `./Start.sh` with the default profile. In the local browser, select
**Settings → General → Open in VS Code**. This opens the running Urd server in stable desktop
VS Code, installing the bundled extension if missing. Approve the VS Code prompt if you initiated it.
The action is hidden over LAN, inside the sidebar and on headless or isolated launches.

On Windows, start Urd with the default profile and select **Open in VS Code** in the system tray.

For manual setup on Windows, Linux or macOS, use a [build](#build-from-source) that includes
`app/vscode/urd.vsix`. In desktop VS Code, run **Extensions: Install from VSIX…** and select
that file. Open **Urd** in the Activity Bar, choose the trusted folder containing `Start.exe`
(Windows) or `Start.sh` (Linux and macOS), then select **Open Urd**.

The separate [Marketplace preview package](releases/guide.md#marketplace-wrapper) is for local
trials, not part of the portable download. It opens the sidebar on first use and installs a
verified copy automatically. Subsequent VS Code launches start Urd or reconnect in the
background. If the download is unavailable and Urd is already running, choose **Connect to
running Urd…** and select a trusted Urd folder. The extension runs its status command once
without saving your selection.

Both packages use the same normal local profile. Closing VS Code leaves Urd running.
Launching a newer runtime can upgrade that profile beyond the reach of older standalone builds.
See [VS Code distribution](releases/guide.md#vs-code-distribution) for platform details.

## LAN access

**Trusted networks only.** Anyone on the LAN can use Urd and saved logins without signing in.

Enable [LAN access](development/server.md#http-and-local-access) in **Settings → General**.
Open the displayed address on your other device.

## Linux over SSH

Run `./Start.sh --no-open` on the server. Forward the printed port (here `43210`) from your computer:

```sh
ssh -N -L 127.0.0.1:43210:127.0.0.1:43210 user@server
```

Open the printed URL locally. [Headless credential setup](features/profile-secrets.md#headless-linux-system-service)

## Separate profiles

Copies share a [profile](releases/guide.md#profiles-and-activation) by default.
Add `--isolated-profile` for a temporary profile or `--data-root <absolute-path>` for a persistent one.

## Build from source

Run `urd build` from the repository root. Without the CLI, use `.\scripts\build.cmd`
(Windows) or `bash scripts/build.sh` (Linux and macOS).

Launch Urd from the [output folder](releases/guide.md#build-and-package-editable-source).
