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

## Documentation

[Other setups](docs/other-setups.md) · [Chat](docs/features/transcript.md#chat-basics) · [Browser](docs/features/browser.md) ·
[Providers](docs/features/providers.md) · [CLI](docs/development/server.md#local-cli) ·
[Customization](docs/releases/customization.md) · [Development](docs/README.md)

[GNU AGPL v3](LICENSE)
