<h1 align="center">
  <img src="source/vscode/icon.png" width="56" alt=""><br>
  Urd
</h1>

<p align="center">A customizable AI agent with first-class parallelism and an integrated browser.</p>

<h2 align="center">Download Urd</h2>

<p align="center">
  <strong><a href="https://github.com/OwanL/urd/releases/download/v0.1.0-preview.7/Urd-win-x64-0.1.0-preview.7.zip">Windows&nbsp;x64&nbsp;(.zip)</a></strong> &nbsp;&nbsp;
  <strong><a href="https://github.com/OwanL/urd/releases/download/v0.1.0-preview.7/Urd-linux-x64-0.1.0-preview.7.tar.gz">Linux&nbsp;x64&nbsp;(.tar.gz)</a></strong> &nbsp;&nbsp;
  <strong><a href="https://github.com/OwanL/urd/releases/download/v0.1.0-preview.7/Urd-osx-arm64-0.1.0-preview.7.tar.gz">macOS&nbsp;Apple&nbsp;Silicon&nbsp;(.tar.gz)</a></strong>
</p>

<p align="center">
  <a href="https://github.com/OwanL/urd/releases/tag/v0.1.0-preview.7">v0.1.0-preview.7</a> (unsigned) ·
  <a href="https://github.com/OwanL/urd/releases">All releases</a> ·
  <a href="#getting-started">Getting started</a> ·
  <a href="docs/README.md">Documentation</a>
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

## Getting started

1. [Download the archive for your platform](#download-urd) and extract it to a writable folder.
2. Run `Start.exe` on Windows or `./Start.sh` on Linux and macOS. Urd opens in your browser.
3. Choose a project folder and [connect a provider](docs/features/providers.md): ChatGPT,
   GitHub Copilot, the OpenAI API or an OpenAI-compatible server such as Ollama. You can
   assign the same model to all three sizes.

**Try it:** “Trace a request through this project. In parallel, have a subagent find the
tests that cover it. Link me to the relevant files.”

**The project folder is not a sandbox.** Agents can edit files and run shell commands on
the machine running Urd. Urd listens on loopback by default. Optional LAN access is plain
HTTP with no sign-in; use it only on a trusted network.

<details>
<summary>Profiles and command-line setup</summary>

A normal launch uses the **same per-user profile across copies**. For a fresh trial,
pass `--isolated-profile`. Don't run two hosts on the same profile.

The launcher normally adds `urd` to PATH. In a fresh terminal:

```sh
urd --help
urd status --verbose
```

Without PATH setup, use `./app/Urd.Server --cli --help` (`.\app\Urd.Server.exe --cli --help`
on Windows). See [profile setup](docs/development/server.md#configure-a-profile) for providers,
models and settings, or [build from source](docs/releases/guide.md#build-and-package-editable-source)
if you have a checkout rather than a runnable copy.

</details>

## Work in a chat

Choose a model and send text or images. You can steer while work runs, use Stop or expand
work to inspect tool calls. Reopening a chat doesn't replay its tools.
When an agent has browser pages open, select the globe beside the composer to
[join the live browser](docs/features/browser.md#handoff). Enter secrets on the page, not in chat.

- **Snooze** keeps the chat for later. Closing the browser or quitting Urd doesn't delete chats.
- **Close** on an idle chat permanently deletes its conversation and tool history.
- **Editing a message** replaces later history. It does not undo tool effects.

## Develop Urd

Start with [AGENTS.md](AGENTS.md) and the [documentation map](docs/README.md). To investigate
a session or tool call, use the [Urd skill](source/backend/harness/context/skills/urd/SKILL.md).

| From a source checkout | What happens |
| --- | --- |
| [`urd test`](docs/development/testing.md#verification) | Runs local verification on Linux x64 with installed dependencies. |
| [`urd build`](docs/releases/guide.md) | Stages local edits without changing the running build. |
| [`urd package`](docs/releases/guide.md#build-a-maintainer-release-set) | Archives a clean Git commit, not a staged build. |

Releases include [editable source](docs/releases/customization.md). Use owned test profiles
and fake providers. [Schema upgrades](docs/development/backend.md#storage-and-migration) must be
recoverable from schema 36 onward. Keep behavior consistent across Windows, macOS and Linux;
cross-publishing doesn't qualify native behavior. See the [architecture overview](docs/architecture/overview.md)
for system boundaries and [testing](docs/development/testing.md#test-scope-and-budget) for the
hard limit on test and helper size.

[GNU AGPL v3](LICENSE)
