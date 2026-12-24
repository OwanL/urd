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

[Download Urd](#download-urd) and extract the archive to a writable folder.
[v0.1.0-preview.7](https://github.com/OwanL/urd/releases/tag/v0.1.0-preview.7) is unsigned.

- **Windows x64:** Double-click `Start.exe`.
- **Linux x64 or macOS (Apple silicon):** Run `./Start.sh` from the extracted folder.
  Keep the terminal open. Press Ctrl+C to stop Urd.

Urd opens in your browser. Choose a project folder and [connect a provider](docs/features/providers.md):
ChatGPT, GitHub Copilot, the OpenAI API or an OpenAI-compatible server such as Ollama.
You can assign the same model to all three sizes.

**Try it:** “Trace a request through this project. In parallel, have a subagent find the
tests that cover it. Link me to the relevant files.”

**The project folder is not a sandbox.** Agents can edit files and run shell commands on
the machine running Urd.

### Other setups

<details>
<summary>Use VS Code on Windows</summary>

Run `Start.exe` with the default profile. From Urd’s system tray menu, choose
[Open in VS Code](docs/releases/guide.md#windows-trial). Urd installs the bundled
extension if needed and opens the sidebar in VS Code.

</details>

<details>
<summary>Connect from another device on your network</summary>

**Use only on a trusted network.** [LAN access](docs/development/server.md#http-and-local-access)
uses plain HTTP without sign-in. Anyone on the network can use Urd and its saved browser logins.

On the machine running Urd, enable LAN access under **Settings → General**. Open the
displayed address on the other device. The setting stays on after restart.

</details>

<details>
<summary>Run on a Linux server over SSH</summary>

Run `./Start.sh --no-open` on the server and leave it running. On your computer, forward
the port in the printed URL. For example, if Urd prints `http://127.0.0.1:43210`, run:

```sh
ssh -N -L 127.0.0.1:43210:127.0.0.1:43210 user@server
```

Use the printed port on both sides and replace `user@server` with your SSH login.
Keep the tunnel open and visit the printed URL locally. LAN access can stay off.
If the server has no desktop keyring, see [Linux credential storage](docs/features/profile-secrets.md#headless-linux-system-service).

</details>

<details>
<summary>Use a separate profile</summary>

By default, all copies share your chats and settings. For a fresh temporary profile, run
`Start.exe --isolated-profile` on Windows or `./Start.sh --isolated-profile` on Linux and macOS.
To reuse a separate profile, pass `--data-root <absolute-path>` instead. Only one host can
use a [profile](docs/releases/guide.md#profiles-and-activation) at a time.

</details>

<details>
<summary>Build from source</summary>

From the repository root, run `urd build`. If you don’t have the CLI yet, run
`.\scripts\build.cmd` on Windows or `bash scripts/build.sh` on Linux and macOS.
Run `Start.exe` or `./Start.sh` from the [build folder](docs/releases/guide.md#build-and-package-editable-source)
printed at the end, not from the repository root.

</details>

## Documentation

[Working in a chat](docs/features/transcript.md#chat-basics) · [Browser](docs/features/browser.md) ·
[Providers](docs/features/providers.md) · [Command line](docs/development/server.md#local-cli) ·
[Customization](docs/releases/customization.md) · [Development](docs/README.md)

[GNU AGPL v3](LICENSE)
