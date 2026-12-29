# Urd

Urd is a customizable AI coding agent with parallel subagents and an integrated browser. Work in the VS Code sidebar or open the same conversation in your browser.

![Urd turns 500 survey responses into a chart on a slide.](https://raw.githubusercontent.com/OwanL/urd/main/docs/demos/survey-to-slide.gif)

*Urd turns 500 survey responses into a chart on a slide. Edited demo with sample data.*

## Working with Urd

Ask Urd to investigate a bug. It can trace the code, run tests and check the result in a browser. You can review tool calls and steer the investigation while work runs in the background.

- **Parallel agents.** The main agent works with you on an approach and delegates independent tasks to subagents. You can assign smaller tasks to less expensive models.
- **Integrated browser.** [Join a page](https://github.com/OwanL/urd/blob/main/docs/features/browser.md#handoff) from chat, sign in or complete a step yourself, then hand it back. Browser sign-ins persist across chats.
- **Model choice.** Mix providers and track [estimated costs](https://github.com/OwanL/urd/blob/main/docs/features/usage.md) by provider and session. Use ChatGPT with Codex access, GitHub Copilot, the OpenAI API, Ollama or another OpenAI-compatible endpoint. Provider accounts, limits and charges may apply.

## Quick start

1. Install **Urd** in desktop VS Code. The sidebar opens and downloads the latest Urd release from GitHub. No separate installation is required.
2. Choose a working directory and connect a provider. Urd runs on your computer, not in a remote workspace.
3. Start a chat. To return, select **Urd** in the Activity Bar or run **Urd: Open** from the Command Palette.

**Supported platforms:** Windows x64, Linux x64 and macOS on Apple silicon. On Mac, use native Apple silicon VS Code, not the Intel build under Rosetta. Restricted Mode and virtual workspaces are not supported.

**Permissions:** Use trusted workspaces only. Agents can access files, run shell commands and use the browser with your user permissions. Urd does not automatically send your active editor or selection to a model. Your chosen provider receives chat content and relevant tool results.

## Downloads and updates

The extension checks GitHub on startup for new releases, including previews. It downloads the archive for your platform (about 166–222 MB) and verifies its size and SHA-256 checksum. Preview runtimes are unsigned. Windows may also download Portable Git if Git Bash is unavailable.

Urd starts in the background or reconnects to the running server. Closing VS Code does not stop ongoing work. Updates take effect the next time the extension starts Urd. The sidebar and standalone app share chats, settings and connections. Starting a newer version may upgrade the profile so older versions can no longer open it. Uninstalling the extension does not delete the profile or stop Urd.

## Reconnecting

- **Already running Urd?** On Windows or Linux, choose **Open in VS Code** in standalone Urd. On macOS, open the sidebar from VS Code.
- **Download failed?** Select **Try again**. A complete cached copy can reopen offline. If GitHub is unavailable and Urd is running, choose **Connect to running Urd…** and select a trusted folder containing `Start.exe` or `Start.sh`. The extension runs that copy’s status command once to find the default profile. It does not save the folder or start another server.
- **Server stopped?** Copy unsent text before running **Urd: Open**. Reconnecting on a different port can discard drafts.

[Documentation](https://github.com/OwanL/urd/tree/main/docs) · [Report an issue](https://github.com/OwanL/urd/issues) · [Source](https://github.com/OwanL/urd) · [GNU AGPL v3](https://github.com/OwanL/urd/blob/main/LICENSE)
