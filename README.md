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

## What is Urd?

Urd is an agentic development environment similar to [Pi](https://pi.dev/), designed to make
working with agents fast, interactive and cost-efficient.

The primary agent acts as an orchestrator. It works with you to establish an approach, then
delegates work to [subagents](docs/architecture/sessions.md#bounded-delegation) that can run
in parallel on less expensive models.

Urd supports background tool calls, leaving the primary agent free to answer questions,
discuss changes and coordinate ongoing work without waiting for each task to finish.

- **Provider management.** Mix and match providers, toggle their availability and track
  [estimated costs](docs/features/usage.md) by provider and session.
- **Integrated browser.** Urd runs headless Chromium with a persistent browser profile.
  You can [take over a page](docs/features/browser.md#handoff) directly from chat, sign in and
  hand it back. Your sign-ins persist between sessions, just as they would in a regular browser.
- **Customization.** Every download includes [Urd’s source code](docs/releases/customization.md).
  Built-in [build management](docs/releases/guide.md#build-management-and-hot-swap) lets you switch
  between custom builds directly from the UI, particularly useful for home server setups.

## Quick start

[Download](https://github.com/OwanL/urd/releases) and extract Urd.

- **Windows:** Open `Start.exe`.
- **Linux or macOS (Apple silicon):** Run `./Start.sh` and leave the terminal open.

Urd will open in your browser and guide you through the initial setup.

## Supported providers

- ChatGPT (plans with Codex access)
- GitHub Copilot
- [OpenCode Go](docs/features/providers.md#opencode-go) (browser sign-in or workspace API key)
- OpenAI API (API key)
- Ollama
- Other OpenAI-compatible endpoints (Responses or Chat Completions)

## Documentation

[Chat](docs/features/transcript.md#chat-basics) · [Providers](docs/features/providers.md) · [VS Code](docs/other-setups.md#vs-code) ·
[Other setups](docs/other-setups.md) · [CLI](docs/development/server.md#local-cli) · [Development](docs/README.md)

[GNU AGPL v3](LICENSE)
