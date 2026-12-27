<h1 align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="source/branding/urd-wordmark-on-dark.svg">
    <img src="source/branding/urd-wordmark-on-light.svg" width="101" height="32" alt="Urd">
  </picture>
</h1>

<p align="center">A customizable AI agent with first-class parallelism and an integrated browser.</p>

<p align="center">
  <a name="download-urd"></a>Download:
  <strong><a href="https://github.com/OwanL/urd/releases/download/v0.1.0-preview.8/Urd-win-x64-0.1.0-preview.8.zip" title="Download Urd for Windows x64 (.zip)">Windows</a></strong> ·
  <strong><a href="https://github.com/OwanL/urd/releases/download/v0.1.0-preview.8/Urd-linux-x64-0.1.0-preview.8.tar.gz" title="Download Urd for Linux x64 (.tar.gz)">Linux</a></strong> ·
  <strong><a href="https://github.com/OwanL/urd/releases/download/v0.1.0-preview.8/Urd-osx-arm64-0.1.0-preview.8.tar.gz" title="Download Urd for macOS on Apple silicon (.tar.gz)">macOS</a></strong>
</p>

<p align="center">
  <img src="docs/demos/survey-to-slide.gif" width="100%" alt="Urd creates a slide with a chart of the five most requested features." title="Edited demo with sample data and automated inputs.">
  <br>
  <sub>Demo showing how Urd turns 500 survey responses into a graph on a slide.</sub>
</p>

Urd is a local agent harness with a lightweight, responsive UI. You can steer an agent
mid-task, and it can keep working while you answer its questions. When it finishes,
tool calls and subagent activity fold into a single line.

- Open the agent’s [live browser](docs/features/browser.md#handoff) from chat, sign in and hand the tab back.
- Run [subagents in parallel](docs/architecture/sessions.md#bounded-delegation). Mix providers and pick models for small, medium and large tasks.
- See where agents spend their time and track [estimated API costs](docs/features/usage.md) by model.
- Add [skills](docs/architecture/context.md#starting-context) or [rebuild Urd](docs/releases/customization.md) from the included source.

## Quick start

[Download](#download-urd) and extract Urd.

- **Windows x64:** Open `Start.exe`.
- **Linux x64 or macOS (Apple silicon):** Run `./Start.sh` and leave the terminal open.

In your browser, choose a working folder, connect a [provider](docs/features/providers.md) and
assign models. Urd supports ChatGPT, GitHub Copilot, the OpenAI API and OpenAI-compatible servers.

**Agents can run commands and edit files outside your working folder.** With
[LAN sharing](docs/other-setups.md#lan-access) enabled, anyone on your network can use Urd and its saved logins.

## Guides

[Chat](docs/features/transcript.md#chat-basics) · [VS Code](docs/other-setups.md#vs-code) ·
[Other setups](docs/other-setups.md) · [CLI](docs/development/server.md#local-cli) · [Development](docs/README.md)

[GNU AGPL v3](LICENSE)
