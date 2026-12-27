<h1 align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="source/branding/urd-wordmark-on-dark.svg">
    <img src="source/branding/urd-wordmark-on-light.svg" width="101" height="32" alt="Urd">
  </picture>
</h1>

<p align="center">A customizable AI agent with first-class parallelism and an integrated browser.</p>

<p align="center">
  <a name="download-urd"></a>Download:
  <strong><a href="https://github.com/OwanL/urd/releases/download/v0.1.0-preview.7/Urd-win-x64-0.1.0-preview.7.zip" title="Download Urd for Windows x64 (.zip)">Windows</a></strong> ·
  <strong><a href="https://github.com/OwanL/urd/releases/download/v0.1.0-preview.7/Urd-linux-x64-0.1.0-preview.7.tar.gz" title="Download Urd for Linux x64 (.tar.gz)">Linux</a></strong> ·
  <strong><a href="https://github.com/OwanL/urd/releases/download/v0.1.0-preview.7/Urd-osx-arm64-0.1.0-preview.7.tar.gz" title="Download Urd for macOS on Apple silicon (.tar.gz)">macOS</a></strong>
</p>

<p align="center">Urd groups 500 survey responses in Google Sheets, asks for approval, then adds a chart to Google Slides.</p>

<p align="center">
  <img src="docs/demos/survey-to-slide.gif" width="100%" alt="Urd charts the five most requested features and pairs the chart with a survey quote on slide 6.">
  <br>
  <sub>Edited demo with sample data and automated inputs. Google sign-in is simulated.</sub>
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

## Documentation

[Other setups](docs/other-setups.md) · [Chat](docs/features/transcript.md#chat-basics) · [Browser](docs/features/browser.md) ·
[Providers](docs/features/providers.md) · [CLI](docs/development/server.md#local-cli) ·
[Customization](docs/releases/customization.md) · [Development](docs/README.md)

[GNU AGPL v3](LICENSE)
