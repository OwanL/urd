# Urd

Urd is a lightweight, first-party agent workspace, starting with software development.
It rebuilds Pie's settled product direction without depending on Pi or another complete
agent runtime. The aim is less code and coupling, not a different product for its own sake.

## Current status

The C# Core runs durable sessions through real provider-managed clients and SQLite.
It supports exact Send retries, input while busy, configured tool continuation, addressed
Stop, bounded history/content reads and provider-reported token usage capture. A Send fixes
its connection, model and reasoning choice for that execution; retrying it keeps the original
submission. Provider-specific context is saved separately from visible text.

The ASP.NET Core host serves the Preact browser workspace and its HTTP APIs. It listens on
loopback by default; optional LAN hosting binds private IPv4 addresses separately, is off by
default, and has no sign-in. Enable it only on a trusted network. The UI has local tabs, drafts,
model/reasoning selection, Send/Stop and provider settings.
When an agent has a page open, select the globe on the composer’s upper-right edge to join the browser and type directly into it.
Drag the title bar to a chat edge for a split, or away from the edge to float. Drag a border or corner to resize the window; the page follows the window’s proportions and stays at desktop scale even in a small viewer.
Minimize hides the viewer without closing the agent’s page.
Paste screenshots directly into chat with an image-capable model. Images can be added or removed
in drafts and inline edits, and appear in the transcript. Reference other files by path in the prompt.
User messages can be edited inline: Save stops current work, replaces the later conversation
and starts a new response. Editing does not undo tool effects. Schema 36 is the first database
version supported for automatic upgrades in future builds. Older experimental schemas are
not supported; see [backend development](docs/backend-development.md).
History metadata, not-sent inputs and one shared event stream support transcript updates.
An open Urd page plays different chimes for new questions and completed responses after you
interact with it. Background tabs can play them too. Mute them in Settings → General.
Closing an idle chat from its tab permanently deletes its conversation and tool history.
Closing the browser or quitting Urd does not delete open chats. Right-click an idle tab to snooze
it until later without losing history or drafts. The header moon shows snoozed chats and can
restore them early. Restoring a chat does not select it or start work.

Windows file/shell tools, browser navigation through older history and on-demand tool-body
inspection are available. Host startup records interrupted executions without replay; broader
recovery remains unfinished. Prompts can queue during compaction, but there is no general after-run
queue. Transcript virtualization, images and storage caching are active work; transcript records
distinguish approved requirements from delivered behavior. Reopening does not replay work.

## Start here

- [Customize Urd](source/backend/harness/context/skills/customize-urd/SKILL.md): the bundled skill for editing Urd itself, staging a build, or packaging changes without switching the running copy.
- [Documentation index](docs/README.md): current guides, decisions and evidence.
- [Package a release](docs/portable-releases.md#build-a-release-set): run `node scripts/package.mjs --all` to create the portable Windows, Linux and macOS archives from one clean commit.
- [Source history in your copy](docs/source-tracking.md): every new package has a local Git baseline. Review edits, restore a file, or bring your commits to a newer release.
- [Private Windows trial](docs/first-windows-release-plan.md#run-the-portable-trial): run, customize, or package a portable copy. Choose [**Open in VS Code**](docs/first-windows-release-plan.md#open-the-same-copy-in-vs-code) in a new Windows copy’s tray to see the same chats in the editor.
- [Backend development](docs/backend-development.md) and [local server](docs/server-development.md):
  pinned SDK, builds, data ownership and run commands.
- [Browser development](docs/browser-development.md): UI toolchain, builds and local verification.
- [Provider management](docs/provider-management.md): supported connections, settings and qualification.
- [Product direction](docs/product-direction.md): constraints and reasons behind the rebuild.
- [Architecture](docs/ARCHITECTURE.md): decisions, responsibilities and remaining design work.

Build the UI before the Server when staging browser assets. Verification stays local;
see [test scope](docs/testing.md). Do not use a user's live profile or provider account
for tests without separate authorization.

## Project rules

Keep first-party code small, readable and responsive. Tests/helpers must not exceed
application source size. Share backend work across clients; retain source-based customization
rather than building an extension platform. Browser delivery comes first, then desktop/VS Code;
OS rollout is Windows, macOS, Linux. Urd is single-user and local-first, with optional LAN
access and Tailscale planned; this is not shared hosting. There is no Pie-data migration
requirement.

Settled Pie behavior is a reference, not a mandatory parity checklist. Preserve useful
capabilities; challenge complexity with evidence rather than silently cutting scope.
Research and old approval records are not permission to implement unrelated proposals.

Urd uses the [GNU AGPL v3 license](LICENSE).
