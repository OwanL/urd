<h1 align="center">
  <img src="source/vscode/icon.png" width="56" alt=""><br>
  Urd
</h1>

<p align="center">A customizable AI agent with first-class parallelism and an integrated browser.</p>

<p align="center">
  <strong><a href="https://github.com/OwanL/urd/releases">Download Urd</a></strong> ·
  <a href="#getting-started">Getting started</a> ·
  <a href="docs/README.md">Documentation</a>
</p>

## Getting started

Extract to a writable folder. Launch `Start.exe` on Windows or `./Start.sh` on Linux and
macOS. A normal launch uses the **same per-user profile across copies**. For a fresh trial,
pass `--isolated-profile`. Don't run two hosts on the same profile. Urd listens on loopback
by default; optional LAN access is plain HTTP with no sign-in. Use it only on a trusted network.

A normal launch registers `urd` on PATH when needed. In a fresh terminal:

```sh
urd --help
urd status --verbose
```

Without PATH setup, use `./app/Urd.Server --cli --help` (`.\app\Urd.Server.exe --cli --help`
on Windows). See [profile setup](docs/development/server.md#configure-a-profile) for providers,
models and settings, or [build from source](docs/releases/guide.md#build-and-package-editable-source)
if you have a checkout rather than a runnable copy.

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
