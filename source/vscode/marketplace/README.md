# Urd

Use Urd’s local AI workspace in the VS Code sidebar. Start a chat, delegate work to parallel agents, review tool calls, and take over the integrated browser. Switch between the sidebar and your usual Urd browser window without losing your place in a conversation.

## Getting started

Install the extension in desktop VS Code. The sidebar opens once, downloads the newest Urd release for your platform from GitHub, verifies its size and SHA-256 checksum, and starts Urd locally. If setup fails, select **Try again** in the sidebar. Choose a provider and working directory in Urd’s normal setup. No separate Urd installation is required.

- **Platforms:** Native desktop VS Code on Windows x64, Linux x64 or macOS arm64 (Apple silicon). Use the Apple silicon build of VS Code, not the Intel build under Rosetta. Urd runs on the local desktop, not a remote workspace. Restricted Mode and virtual workspaces are not supported.
- **Download:** approximately 166–222 MB depending on platform. Windows may also download Portable Git if Git Bash is unavailable. Preview runtimes are unsigned.
- **Providers:** ChatGPT with Codex access, GitHub Copilot, OpenAI API, Ollama and other OpenAI-compatible APIs. Provider accounts, limits and charges may apply.

## Using Urd

Select **Urd** in the Activity Bar or run **Urd: Open**. On later VS Code launches, the extension starts Urd in the background or reconnects to the running server. Closing VS Code does not stop Urd or its ongoing work. If the server stops, copy any unsent text before running **Urd: Open**. Reconnecting on a new port can discard drafts.

A complete cached copy can reopen offline. If GitHub is unavailable and Urd is already running, choose **Connect to running Urd…** and select a trusted Urd folder containing `Start.exe` or `Start.sh`. The extension runs that copy’s status command once to find the default profile. It does not start another server or save the folder. Repairs and online providers still require a connection.

This is the full local Urd application, not a sandbox for agent commands. Agents can use your local files, shell and browser with your user permissions. Only use trusted workspaces. Urd does not automatically send your active editor or selection to a model. The provider you configure receives requests including chat content and relevant tool results. Browser sign-ins persist across chats.

## Existing users and updates

If the sidebar still shows the old **U** icon after an upgrade, run **Developer: Reload Window** from the Command Palette to refresh it.

On Linux and Windows, **Open in VS Code** in standalone Urd opens the running session in the sidebar. On macOS, open the sidebar from VS Code instead.

On startup, the extension checks GitHub for the newest published Urd release, including previews. It downloads new versions automatically without waiting for an extension update. If Urd is already running, the extension reconnects without restarting it. The new version takes effect the next time the extension starts Urd.

The extension shares the normal Urd profile, including chats, settings and connections. Starting a newer runtime may upgrade the shared profile so that older standalone versions can no longer open it. Uninstalling the extension is not a way to delete profile data or stop an active server.

[Getting started](https://github.com/OwanL/urd#quick-start) · [Documentation](https://github.com/OwanL/urd/tree/main/docs) · [Report an issue](https://github.com/OwanL/urd/issues) · [Source and AGPL v3 licence](https://github.com/OwanL/urd)
