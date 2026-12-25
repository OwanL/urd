# Other setups

## VS Code (Windows)

Start Urd with the default profile. In the system tray, select
[Open in VS Code](releases/guide.md#windows-trial).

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
