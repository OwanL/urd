# UI development

This guide covers the browser client, state ownership and local checks. Follow the repository
[UI guidance](../../AGENTS.md) for interaction and visual decisions; use
[testing guidance](testing.md) to choose the smallest useful verification.

## Start here

- [Workspace composition](#workspace-composition) — find the owner before changing behavior.
- [Where to save state](#where-to-save-state) — distinguish profile settings from browser state.
- [Source layout](#source-layout) — locate feature code and its tests.
- [Toolchain and checks](#toolchain-and-checks) — pinned tools and commands.
- [Inspect the screen](#building-and-inspecting-the-screen) with an owned loopback fixture or [compare design studies](../mockups/README.md).
- [Transcript behavior](../features/transcript.md) and [transcript architecture](../architecture/transcript.md).

The browser is Preact over typed HTTP clients. Vite builds assets served by the same loopback
Server; there is no separate production server, API proxy or browser-side provider SDK. Credentials
stay in the backend. Session changes use a server-sent event stream; transcript windows are bounded
and detailed content is fetched on demand.

## Workspace contracts

- [Setup](server.md#profile-setup-http-contract) gates the workspace until its required
  settings are saved, including assignments for all three model buckets. Both setup and Settings
  use the same [source picker](../../source/ui/src/setup/SourceIgnorePicker.tsx). Checked means
  included. Folder rules cover future descendants, not just loaded rows. Preserve mixed states
  and [save individual changes](../../source/ui/src/setup/useSourcePreferences.ts), not the scan result.
- New chat is a browser-local draft, not a session tab. Its first Send is prepared and journaled
  separately from an existing chat's prompt queue. A missing acknowledgement is uncertain: check
  the exact receipt and only retry the original operation. Do not invent a new operation or rewrite
  a frozen request. See [draft recovery](#draft-and-command-recovery),
  [PromptQueueCommands](../../source/ui/src/workspace/commands/PromptQueueCommands.ts) and
  [the server contract](server.md#session-commands-and-reads).
- A saved model choice binds to its provider connection and model, not just matching display labels.
  Catalog refreshes must not silently rebind it. Keep queued and paused selections distinct, and
  hide reasoning choices when there is no effective model. Deduplicate provider IDs only in editable
  choices; `null` means Automatic and `[]` means none. Do not repair or replay a malformed frozen
  preparation.
- Child conversations are read-only views. They show the child's model, metrics and transcript;
  only the primary chat can send, stop work or open model/reasoning pickers. Use the shared context
  severity: warning at 70%, critical at 85%, and no severity without a known capacity.
- Host-shared tab order and pins are separate from browser-local active selection, drafts and
  reading position. Selecting an open tab switches the pane and composer immediately. Show cached
  messages while refreshing, but gate commands on confirmed session facts; see
  [transcript architecture](../architecture/transcript.md).

For [inline editing](../features/transcript.md#work-and-replies), keep the edit draft separate
from the composer and virtualized rows. Opening the editor doesn't stop work. A held Enter
must not also send it. Use the composer's IME guard for Enter and Escape. A fresh Enter or
**Send** stops work, awaits cleanup, replaces later history and starts a response. Preserve the
exact operation if the response is lost. See [MessageEditing](../../source/ui/src/chat/message-editing/MessageEditing.ts)
and [click, touch and keyboard tests](../../source/ui/tests/chat/message-editing/EditableMessage.browser.ts).

## Workspace composition

[`src/workspace/Workspace.tsx`](../../source/ui/src/workspace/Workspace.tsx) connects owners; it should not
become a store for every request lifecycle or feature state.

| Owner | Responsibility |
| --- | --- |
| `WorkspacePersistence` / `usePersistedWorkspace` | Versioned browser-tab state, synchronous updates, draft persistence, read/write failure recovery. |
| `WorkspaceDiscovery` / `useWorkspaceNavigation` | Session membership, explicit navigation, deep links and selection fallbacks without replacing surviving drafts. |
| `WorkspaceTabSync` | Host-shared tab order and pins; reconcile local previews with host updates. |
| `WorkspaceCommands`, `NewChatDraft`, `MessageEditing` | Separate exact-operation journals for existing-chat commands, first Send and message edits. |
| `useSessionEvents` / `TranscriptSync` | Page event stream, session status and scoped transcript watches. |
| `WorkspaceCommands.forChat` | Current commands for one session, including in-flight receipt checks. Never persist these flags with the draft. |
| [`deriveChatStatus`](../../source/ui/src/chat/activity/ChatStatus.ts) | Combine the journal, session snapshot and commands into one run and model selection for the chat and composer. |
| `Chat` / `WorkspaceChatPane` | Display the transcript, status and composer. Own local interactions such as focus and a draft waiting for uploads. |
| `usePreferences` | Profile preference snapshot and saves shared across clients. |

Keep responsibilities with their feature. Pass dependencies explicitly; do not add a global event bus
or state framework for code that has one real caller.

Keep the setup check in the initial bundle. The [setup gate](../../source/ui/src/setup/SetupGate.tsx)
loads the wizard only when required. It shares a [deferred bundle](../../source/ui/src/preferences/ProfileTools.ts)
with Settings and the folder picker. Open them through [the loader](../../source/ui/src/preferences/ProfileToolsLoader.tsx)
so a static import doesn't pull the whole bundle back into startup. After chat is ready, idle time
warms the code and styles without mounting panels or reading their data.

## Source layout

`source/ui/src/` is feature-oriented. Use the owning folder rather than placing new logic in the shell.
Do not infer a strict import graph from folder names; inspect actual imports before changing a
boundary.

| Folder | Owns |
| --- | --- |
| `workspace/` | Application shell, tabs, navigation, browser state and workspace commands. |
| `chat/` | One chat view: composer, transcript, message editing, prepass, subagents and working directory. |
| `sessions/` | Session clients, event stream and transcript protocol/contract types. |
| `providers/` | Connections, model catalogs, model selection and provider settings. |
| `preferences/`, `settings/`, `setup/` | Profile preference client/hook and the pages that edit those settings. |
| `controls/`, `folder-browser/`, `http/`, `markdown-rendering/` | Shared controls, filesystem navigation, request helpers and render policy. |
| `build-management/`, `mcp/`, `profile-secrets/`, `usage/` | Their respective feature clients and UI. |

`source/ui/tests/` mirrors `src/` by feature. Keep unit, browser and integration tests with
that feature's fixtures. For example, the tests for `src/chat/message-editing/` belong in
`tests/chat/message-editing/`. Group tests further by behaviour when useful; don't reorganise
production code just to match a test subfolder. Keep fixtures used by several features in
`tests/support/fixtures/` and shared test helpers and servers in `tests/support/`. Use them
instead of a personal profile or real provider account. Manual previews live in `mockups/`,
outside the test tree.

The UI check warns when a directory has more than 20 immediate entries, including hidden
files and subdirectories. It excludes only the generated `dist/` and `node_modules/` at the
project root. This is a prompt to review the grouping, not a limit. Keep cohesive directories
intact. When splitting out a responsibility, update imports and tests together.

## Where to save state

Use [PreferencesClient](../../source/ui/src/preferences/PreferencesClient.ts) and
[usePreferences](../../source/ui/src/preferences/usePreferences.ts) for settings that follow the
user across browsers, devices and the VS Code sidebar. Validate and persist changes in the
[profile backend](backend.md#settings), then use the shared snapshot rather than a browser copy. Keep effective
defaults in shared preference code. Reuse the owning subsystem for host or workspace settings that
already have one.

Browser storage is for intentionally browser- or tab-local state, such as an unsent draft, command
journal or reading position. Use the owning persistence mechanism, version its shape and discard
incompatible saved state rather than migrating it. Do not import obsolete browser settings; use the
saved profile choice or its default. This browser-state rule is separate from durable database
schema migrations.

### Draft and command recovery

- [WorkspacePersistence](../../source/ui/src/workspace/WorkspacePersistence.ts) saves ordinary
  drafts per chat in `sessionStorage`. If the workspace is valid but one overlay is corrupt,
  restore just that chat's last full snapshot. A storage read failure isn't corruption. Block
  dispatch until retry succeeds. Only generated-title cache writes are batched; draft and
  command journal writes stay synchronous.
- [NewChatDraft](../../source/ui/src/workspace/new-chat/NewChatDraft.ts) owns the first Send journal.
  Image bytes stay in IndexedDB until upload. Preparation and upload don't open a tab; only a
  matching acceptance does. If the server already prepared the chat, keep its ID. Check live
  settings before a fresh Send, not before checking a possible dispatch or retrying its exact
  submission. Don't silently discard a damaged journal.
- [ReceiptRequests](../../source/ui/src/workspace/commands/ReceiptRequests.ts) tracks existing-chat Send,
  Continue, edit and queued prompt requests. Hiding the page cancels receipt reads, never submissions.
  Returning can start a fresh read before the cancelled request finishes. A late response must
  neither update the journal nor retire the new read.
- Exercise [failed reads and writes](../../source/ui/tests/workspace/WorkspacePersistence.test.ts),
  [first Send](../../source/ui/tests/workspace/new-chat/NewChatDraft.test.ts) and
  [existing-chat recovery](../../source/ui/tests/workspace/commands/WorkspaceSubmissionRecovery.test.ts)
  separately. A missing receipt doesn't prove refusal.

## Markdown rendering

The server formats committed Markdown into typed, independently renderable blocks. The browser
renders those blocks in the transcript's virtual list; it does not parse a whole message or create
one window per message. Preserve source ranges, stable block identity and the existing link/image
policy when changing [`TranscriptMarkdown`](../../source/ui/src/chat/transcript/markdown/TranscriptMarkdown.tsx)
or shared `markdown-rendering/` code.

Reader-facing behavior belongs in the [transcript feature guide](../features/transcript.md).
Projection, cache, watch and qualification contracts belong in
[transcript architecture](../architecture/transcript.md).

## Conversation feedback

Put work feedback in the scrollable transcript tail, not a competing footer above the composer.
Show one current phase and distinguish pending, running, completed, failed and uncertain outcomes.
[Send and Continue](../../source/ui/src/chat/composer/ComposerSubmission.ts) are different actions:
an eligible empty composer can offer Continue without adding a message. Unclaimed input can be
removed without stopping work. Claimed input shows **Preparing** until the [send attempt](../architecture/execution.md#send-attempt-and-result-recording);
the [preview](server.md#session-commands-and-reads) isn't committed history. Keep recovery actions
tied to the exact operation.

The [Context control](../../source/ui/src/chat/composer/SessionIndicators.tsx) reveals **Compact** on
hover or focus. It's also under **More** when space is tight. Use **Cancel** for a queued
compaction, **Stop** once it starts. Read queued and running states from the snapshot, not
just the [operation receipt](server.md#manual-compaction). Keep the draft intact. A successful
compaction adds **History compacted** with an on-demand summary; don't add a marker or retry
a skipped or failed request automatically.

## Shared UI controls

Use [Popover](../../source/ui/src/controls/Popover.tsx) or [HoverPopover](../../source/ui/src/controls/HoverPopover.tsx)
for interactive anchored panels and [Tooltip](../../source/ui/src/controls/Tooltip.tsx) for descriptive hints.
Keep panel content reachable across its pointer gap, keyboard-operable, dismissible with Escape and
focus-safe. Use `IconButton` for icon-only actions so their accessible name is part of the control.
Do not add native `title` hints or native select menus alongside the shared controls.

## Transport and selection ownership

`SessionClient` and `ProviderClient` construction does no I/O. Callers own selection,
cancellation and retries. Abort obsolete reads. Keep [provider reasoning policy](../features/providers.md#shared-model-requests)
out of transport code.

For [MCP Connect or Reconnect](../../source/ui/src/mcp/McpSettingsController.ts), a lost or unusable
acknowledgement means **unknown**. Clear the credential field, refresh the server list once and
never replay the POST automatically. Neither absence nor a pre-existing entry proves the outcome.
Test [uncertain starts separately from confirmed rejections](../../source/ui/tests/mcp/McpSettingsController.test.ts).

## Toolchain and checks

Use the pinned [Node](../../source/ui/.node-version) and [npm](../../source/ui/package.json)
versions. Run from `source/ui/`. `npm ci` replaces `node_modules`; coordinate with other
agents sharing the checkout.

```sh
npm ci      # first run or after lockfile changes
npm run check
npm test
```

| Command | Boundary |
| --- | --- |
| `npm run check` | Directory and test checks, formatting, typed Oxlint and strict TypeScript compilation. |
| `npm test` | Node tests under `tests/**/*.test.ts`; no Chromium launch. For one file: `node --test tests/workspace/new-chat/NewChatDraft.test.ts`. |
| `npm run test:browser` | Chromium interaction/layout tests. Install the pinned browser when needed with `npx playwright install chromium`. Server-backed cases also need built UI assets and the Release backend test assembly. |
| `npm run build` | Build static assets into `source/ui/dist`; it does not start a server. |
| `npm run test:integration` | Real test Server and owned loopback model fixture. Requires built UI assets and a Release `Urd.Backend.Tests.dll`; it does not use a personal profile. |

`npm run check` fails on [Oxlint](../../source/ui/.oxlintrc.json) warnings, not directory
size warnings. The rules cover control flow, async work, hooks, list keys and accessibility.
Review new rules against Preact and the test fixtures before enabling them across the UI.

Register cases directly with `node:test` in `*.test.ts` (Node), `*.browser.ts` (Chromium)
or `*.integration.ts` (server). All three runners discover files recursively under `tests/`
and compare test results against the source locations of the declarations. Every file needs
at least one test and each declaration must run at least once. No registration lists, focused,
skipped, TODO or empty cases. Use `node --test` with specific paths for a focused local run
rather than editing the suite.

Browser suites share one Chromium process and a server that bundles each fixture on first use.
Tests still own their browser contexts. For focused checks across separate Node test workers,
share the browser and server with:

```sh
node --test --test-global-setup=./tests/support/BrowserSuite.ts \
  tests/chat/message-editing/EditableMessage.browser.ts tests/chat/subagents/SubagentView.browser.ts
```

It does not replace the standard command.

Run `npm run test:browser` for focus, layout and interaction changes. For persistence, request or
protocol changes, start with the matching Node tests and add browser/integration coverage when the
behavior crosses those boundaries. The full check map is in
[testing guidance](testing.md#verification).

The manual [transcript baseline](../../source/ui/tests/support/TranscriptBaseline.ts) isn't
qualified performance evidence. Its [SQL seed and guard](../../source/ui/tests/support/transcript-baseline/DatabaseFixture.ts)
still describe historical schema 16 while the diagnostic initializes
the current schema. Requalify the seed SQL and guard together before relying on its measurements;
changing the guard alone is not enough.

## Building and inspecting the screen

Run `npm run build` from `source/ui/`, then build the owned Release backend test assembly from
`source/` after the [locked restore](backend.md#prerequisite-and-commands):

```sh
dotnet build tests/Urd.Backend.Tests/Urd.Backend.Tests.csproj -c Release --no-restore
```

Set `URD_TEST_SERVER_ASSEMBLY` only when selecting another isolated `Urd.Backend.Tests.dll`.
For the real Release server, follow [server development](server.md#run);
build UI assets before the backend so `dist` is staged with the Server.

For manual browser inspection, run `npm run dev:browser:host` from `source/ui/` and open its printed
origin. It starts an owned test Server with a credential-free loopback model fixture; it is a
fixture host, not a test command or production profile. The fixture owns its temporary data and
processes. Stop it with Ctrl+C. Neither it nor the browser/integration tests authorize real-account
or provider requests.
