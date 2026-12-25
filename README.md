<h1 align="center"><img src="source/vscode/icon.png" width="40" align="top" alt=""> Urd</h1>

<p align="center">A customizable AI agent with first-class parallelism and an integrated browser.</p>

<p align="center">
  <a name="download-urd"></a>Download:
  <strong><a href="https://github.com/OwanL/urd/releases/download/v0.1.0-preview.7/Urd-win-x64-0.1.0-preview.7.zip" title="Download Urd for Windows x64 (.zip)">Windows</a></strong> ·
  <strong><a href="https://github.com/OwanL/urd/releases/download/v0.1.0-preview.7/Urd-linux-x64-0.1.0-preview.7.tar.gz" title="Download Urd for Linux x64 (.tar.gz)">Linux</a></strong> ·
  <strong><a href="https://github.com/OwanL/urd/releases/download/v0.1.0-preview.7/Urd-osx-arm64-0.1.0-preview.7.tar.gz" title="Download Urd for macOS on Apple silicon (.tar.gz)">macOS</a></strong>
</p>

<table>
  <tr>
    <th width="33%">Steer parallel work</th>
    <th width="33%">Share the browser</th>
    <th width="33%">Track time and cost</th>
  </tr>
  <tr>
    <td valign="top">
      <!-- Demo: hover a busy tab to show the agent tree, then ask the waiting main agent a question. -->
      Hover over a busy tab to see active agents. Ask a follow-up while they work.
    </td>
    <td valign="top">
      <!-- Demo: fill a saved login, switch chats, return to a sign-in question and dock the browser. -->
      Dock the live page beside your chat, sign in and hand it back to the agent.
    </td>
    <td valign="top">
      <!-- Demo: hover over active tasks, subagents, context, working time and provider costs. -->
      Check context and working time. Hover over a provider for
      <a href="docs/features/usage.md">estimated API costs</a> by model.
    </td>
  </tr>
</table>

Urd is a local-first workspace for software development. Ask it to reproduce a bug in the
browser, trace it through your code and test a fix. Like [Pi](https://pi.dev/), Urd lets
you teach the agent new workflows with [skills](docs/architecture/context.md#starting-context).
You can also [edit and rebuild Urd itself](docs/releases/customization.md) from the source
included in every download.

## Running Urd

[Download](#download-urd) and extract Urd.

- **Windows x64:** Open `Start.exe`.
- **Linux x64 or macOS (Apple silicon):** Run `./Start.sh` and leave the terminal open.

In your browser, choose a project folder, [provider](docs/features/providers.md) and models.

**Agents can run commands and edit files outside your project.**

### Other setups

<details>
<summary>VS Code (Windows)</summary>

Start Urd with the default profile. In the system tray, select
[Open in VS Code](docs/releases/guide.md#windows-trial).

</details>

<details>
<summary>LAN access</summary>

**Trusted networks only.** Anyone on the LAN can use Urd and saved logins without signing in.

Enable [LAN access](docs/development/server.md#http-and-local-access) in **Settings → General**.
Open the displayed address on your other device.

</details>

<details>
<summary>Linux over SSH</summary>

Run `./Start.sh --no-open` on the server. Forward the printed port (here `43210`) from your computer:

```sh
ssh -N -L 127.0.0.1:43210:127.0.0.1:43210 user@server
```

Open the printed URL locally. [Headless credential setup](docs/features/profile-secrets.md#headless-linux-system-service)

</details>

<details>
<summary>Separate profiles</summary>

Copies share a [profile](docs/releases/guide.md#profiles-and-activation) by default.
Add `--isolated-profile` for a temporary profile or `--data-root <absolute-path>` for a persistent one.

</details>

<details>
<summary>Build from source</summary>

Run `urd build` from the repository root. Without the CLI, use `.\scripts\build.cmd`
(Windows) or `bash scripts/build.sh` (Linux and macOS).

Launch Urd from the [output folder](docs/releases/guide.md#build-and-package-editable-source).

</details>

## Documentation

[Chat](docs/features/transcript.md#chat-basics) · [Browser](docs/features/browser.md) ·
[Providers](docs/features/providers.md) · [CLI](docs/development/server.md#local-cli) ·
[Customization](docs/releases/customization.md) · [Development](docs/README.md)

[GNU AGPL v3](LICENSE)
