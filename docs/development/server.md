# Local server development

For a running host, use the [local CLI](#local-cli) to [check logs](#log-windows),
[configure a profile](#configure-a-profile) or [inspect history](#read-only-sql).
For development, see [running from source](#run), [access rules](#http-and-local-access),
[session routes](#session-http-contract) and [shutdown](#data-and-lifetime).

## Run

Use the pinned SDK and locked restore in [backend development](backend.md). The direct server
requires an absolute `--data-root` and `--port`; `0` asks the OS for an available port. Validate
arguments before opening data. For a disposable trial, pass a fresh temporary directory. Do not
run tests against a live user profile. `--isolated-profile` belongs to `Start.sh` / `Start.exe`,
not the direct server.

From `source/`, after the locked restore:

```sh
dotnet build hosting/server --configuration Release --no-restore
dotnet ./hosting/server/bin/Release/net10.0/Urd.Server.dll \
  --data-root /absolute/path/to/temporary-profile --port 0
```

After SQLite opens and Kestrel binds, stdout emits one readiness line with the actual origin:

```json
{"event":"urd-ready","origin":"http://127.0.0.1:56123"}
```

Use that origin; do not guess a port. Startup/framework diagnostics go to stderr. Invalid options
exit 2; startup or run failures exit 1. A direct development launch does not open a browser.
`Start.exe` / `Start.sh` instead default to the OS user's profile, not a build-folder `data/`
directory. Use `--isolated-profile` for a disposable launcher trial or `--data-root` for an
explicit owned profile; those options cannot be combined. The launcher and server require explicit
ownership and cleanup—never remove a profile lock to force a second host to start.

The server build stages the browser bundle into `wwwroot`. Build `source/ui/` first only when the
UI bundle is needed; backend-only builds do not need npm. The managed Chromium install is
provisioned on first browser use on Windows x64, Linux x64 and Apple silicon macOS. Linux also
needs Playwright/Chromium system libraries and a host that permits the Chromium sandbox for an
ordinary user. Keep the sandbox enabled; server startup does not check these prerequisites.

Sessions with a working directory can have file and shell tools on Windows, Linux and macOS.
These tools run with the server user's access: the working directory is not a sandbox and
there are no per-call file approvals. Linux and macOS Bash use a per-call supervisor. macOS
refuses to launch Bash if it cannot verify a private launchd job. Descendants may outlive a
completed call, and cleanup can be uncertain if the supervisor itself is killed. Urd must not
claim cleanup succeeded without confirmation. See [diagnostics](diagnostics.md) for the
local error log and its limits.

## Local CLI

Start with `urd --help` and the relevant group or command `--help`; help is offline and is the
current command reference. Installed `urd` and the running server can be different builds. A
CLI-capable server can also run `Urd.Server --cli <command>`; CLI dispatch occurs before server
initialization.

Profile selection is explicit: append `--data-root <absolute directory>` to select one. Without
it, Urd Bash targets the invoking profile and other shells target the OS user's profile. The
working directory does not select a profile. Profile commands use verified local IPC and check
OS peer identity against the selected profile's exclusive lock; they do not use HTTP or open a
second store. A PID, matching port or failed lookup is not proof of ownership or shutdown. Missing
verification means **unknown**, not stopped. SQL and profile reads need a live host; there is no
offline fallback.

| Command | Contract |
| --- | --- |
| `status` / `open` | Verify and print the loopback origin; `open` also asks the default browser to open it. |
| `status --verbose` | Target, server version, setup, credential-storage, supervision and log-availability checks. |
| `builds` | Current build/schema/trial and a bounded build catalogue; no raw build output. |
| `logs` | Counts and at most 50 timestamped event names from retained structured logs, not details or `server.log`. See [log windows](#log-windows). |
| `sessions` | List, read and manage primary chats, including other chats in the same profile. See [session commands](#session-cli). |
| `settings`, `providers`, `mcp`, `onboarding` | Read/edit preferences, provider connections, MCP servers or setup. Read each group's `--help` before using a subcommand. |
| `sql` | Read-only profile database query; potentially sensitive. See [read-only SQL](#read-only-sql). |
| `test`, `build`, `package` | Run checkout scripts. They use the nearest Urd checkout or `--source`; trust the checkout. Tests require Linux x64, builds stage without activation, and packaging requires a clean local commit. |
| `setup`, `remove`, `--version` | Local command registration/removal or this CLI build's identity; `--version` does not query the server. |

Exit 0 means success, 1 failure or unverified state, 2 invalid usage. Checkout commands return
their script exit code. A lost write reply is not proof that nothing was saved: inspect the
current profile before retrying. The CLI exposes no `start`, `stop`, `restart` or `doctor`
command. See [host control](#host-control) for server and build lifecycle ownership.

### Session CLI

```sh
urd sessions list
urd sessions create --directory /absolute/path/to/project
# Set id to the returned sessionId.
urd sessions rename "$id" "Code review"
urd sessions send "$id" "Review the latest changes"
urd sessions send "$id" "Include the tests"
urd sessions read "$id" --last 20
```

Use the `sessionId` from `create` or `list`. Creation is visible immediately. `rename` accepts
one line of 1–30 characters. It skips automatic naming on a new chat, or waits for title generation
already in progress, not for the main reply. Use the returned title: duplicates get a numbered suffix.

`send` saves each prompt in the chat's queue. The receipt includes `sessionId`, `submissionId`
and `status: "queued"`. This confirms storage, not execution or delivery. Prompts can start a new
turn or steer a running one. Check `list` for `queuedPrompts` (waiting or not yet claimed),
`queueHeld` (interrupted) and `snoozedUntil`. Even after ending a paused run, its queue can
remain held until resumed in the browser. `send` does not resume a queue or wake a snoozed chat.
Check the chat and its queue before retrying an unverified write: each invocation creates a new request.

`send` uses the chat's saved model, falling back to the profile's last human chat selection.
If neither exists, pass `--bucket small`, `medium` or `large` to pick a random available model
from that bucket.

`read` shows the last 20 current-history entries in chronological order. Use `--last 1` through
`--last 60` to count individual messages, tool entries and compactions, not turns. When
`hasMoreHistory` is true, pass `nextCursor` as `--cursor` to read the previous page. Start again
without a cursor if the history revision changes. `truncated` indicates text or entries omitted
to stay within size limits. The latest page includes `lastSettlement` when a run has ended,
even if it failed before producing any entries. This is the chat's last settled execution, not a
receipt for a particular prompt. Check the chat in the browser for failure details.

`stop` interrupts the current execution or ends a paused one. `compact` requests compaction;
`snooze` hides an idle chat until tomorrow at 09:00 server time or for `--minutes N`. Restore
it early from the snoozed chats menu in the browser.
`close` permanently deletes the chat, queued prompts and subagents without confirmation. **This is unrecoverable.**

### Log windows

```sh
urd logs --since 24h
urd logs --since build --summary
urd logs --since 2026-12-20T06:00+13:00 --until 2026-12-20T08:00+13:00
```

`--since` accepts a positive whole-number duration (`s`, `m`, `h`, `d`, `w`), `build`, `lifetime`
or an ISO timestamp with `Z` or an explicit offset. The start is inclusive; `--until` is
exclusive and defaults to now. Durations end at `--until`; a day is 24 hours. `build` starts at
supervisor-recorded readiness, not compilation; `lifetime` starts with the current server process.

`total` and `counts` cover matching recognised events in both retained files; `events` shows at
most the latest 50 names and timestamps. `available: false` means neither log could be read;
`incomplete` or `omitted` means records or list entries may be missing. Missing events do not
prove success or failure. `urd logs` deliberately does not return event details or correlation
IDs; see the [diagnostics gap](diagnostics.md#still-to-decide).

### Configure a profile

For an existing profile, verify the target with `urd status --verbose` before changing it. Do not
start a second copy just because verification failed. For a new profile, launch a supported
portable copy with `./Start.sh --no-open` or `Start.exe --no-open` and leave its terminal open.
Use `urd` from a fresh terminal, or invoke the matching bundled server with `--cli` if PATH is
not set up.

Inspect before editing:

```sh
urd onboarding status
urd providers list
urd settings
urd settings buckets
urd settings sources
```

1. **Connection.** Use `urd providers --help` and `urd providers inspect <id>`. For an existing
   local Ollama server, `urd providers add ollama` adds a keyless binding; it doesn't install
   models. For OAuth, have the user run `sign-in` privately to get the handoff;
   `sign-in-status` checks an attempt without exposing the link. For API keys use protected
   stdin as described by `urd providers set-key --help`. Never put credentials in arguments,
   URLs, chat or ordinary JSON. See [connection types](../features/providers.md).
2. **Discovery.** `urd providers refresh <id>` starts or joins a fetch. Use
   `urd providers refresh-status <operationId>`, then `urd providers models <id>`. Status
   expires on restart, after ten minutes or after 64 newer results; an unknown ID isn't success.
   `urd providers test` sends a live request and may incur charges.
3. **Models.** Fill `small`, `medium` and `large`. Review `urd providers suggestions <id>`
   before supplying its unchanged JSON to `urd providers confirm <id>` on stdin. For manual
   choices see `urd settings bucket --help`. One model can serve all three.
4. **Directory.** Set an explicit default for new sessions, e.g.
   `urd settings set workingDirectory /absolute/project` when unset. Review `urd settings sources`.
   An accepted input freezes that chat's directory, not its filesystem access.
5. **Finish.** Recheck `urd onboarding status`. When ready, run `urd onboarding complete`,
   then `urd open`. Completion records setup; it doesn't prove inference works.

When editing, `urd settings set` uses `--expected` with the **saved** value (e.g.
`savedWorkingDirectory`, not its fallback). Omitting it expects unset or default depth,
not an unconditional write. JSON edits take `expected`, including the exact prior order for
buckets. On conflict, read and review the new value; don't retry automatically.

For [remote MCP servers](../architecture/execution.md#mcp-connections), `urd mcp connect <url>` starts
an attempt. Use `urd mcp status <operationId>` to check it; only `handoff` reveals the private
sign-in URL. See `urd mcp connect-secret --help` for protected input. The tool list is cached;
LAN hosting pauses agent access.

### Read-only SQL

Start with `urd sql --tables` and `urd sql --schema execution_tools`; use one query argument or
pipe one query to `urd sql`. `--cache` selects transcript-rendering cache data and
`--instructions` indexed instruction paths. The command requires a running profile and does not
create or rebuild caches. Limits are 16 KiB per request, 64 KiB per response and 500 rows; narrow
large reads.

This is raw profile-wide access to other chats, tool output and stored credentials, potentially
in plaintext. SQL does not decrypt credentials. Bash commands and results can enter chat history
and model context. Prefer `urd logs` for recent diagnostic counts; SQL is not a transcript
archive or a substitute for a bounded diagnostic reader.

In Urd Bash, single-quote the query or use a quoted heredoc so SQLite binds `$session` to
this chat or agent. It is a filter, not an access boundary. See `urd sql --help` for prompt
history and the [Urd skill](../../source/backend/harness/context/skills/urd/SKILL.md) for tool counts.
[SqlReader](../../source/hosting/server/cli/SqlReader.cs) permits one query per profile. It
isolates the SQLite heap limit in a child process. [SqlQuery](../../source/hosting/server/cli/SqlQuery.cs)
uses SQLite's authorizer, read-only checks and statement tail to restrict the query; don't
replace them with keyword matching. Narrow the query on a timeout; don't queue retries.

### Command setup

A supported default-profile launch can register a stable per-user `urd` entry if none exists.
Inside Urd Bash, the bundled CLI is prepended to that shell's PATH where possible; it does not
change the parent terminal. Explicit-profile, isolated-profile, managed-service and opted-out
launches skip permanent registration. `urd setup` repairs the owned command; `urd remove` removes
the owned PATH entry, not the profile or application. Open a fresh terminal after PATH setup.
Never replace an unrelated `urd` command.

If `urd` is missing, run `./app/Urd.Server --cli setup` or `.\app\Urd.Server.exe --cli setup`
from the intended [portable copy](../releases/guide.md#build-and-package-editable-source).
Setup repairs a missing target; it doesn't retarget a valid command. Unix uses `~/.local/bin`
and a supported shell startup file if needed. Windows uses `%LOCALAPPDATA%\Urd\bin`.
Removal opts out of automatic registration; an inert dispatcher can remain on Windows.

### Host control

Use `Start.exe` / `Start.sh` for a portable launch or `Host.ps1 --standalone` /
`Host.sh --standalone` for an interactive supervisor. The CLI does not manage server processes
or build trials. `urd build` creates an immutable staged build but does not activate it; use
Settings → Builds under the original supervisor to trial, keep or roll back. An unconfirmed
trial rolls back its database and browser-cookie snapshot, not deleted chat images. Recover an
interrupted trial with the original host and state file before starting directly; do not bypass a
service manager. See `urd builds` and the [release guide](../releases/guide.md#build-management-and-hot-swap).

## HTTP and local access

The default Kestrel listener is IPv4 `127.0.0.1`. The host uses an empty builder so ordinary
appsettings, environment and URL providers cannot add listeners or change the data root. Local
requests require a loopback peer and Host `127.0.0.1` with the served port. Forwarded headers are
ignored.

An opt-in LAN listener binds available private IPv4 addresses separately. It accepts private
IPv4 peers and a matching bound Host. LAN access is plain HTTP without sign-in; use it only on a
trusted network. Both listeners share the same browser pages, [saved logins](../features/browser.md#saved-logins)
and prompts. `/api/hosting/lan` reports and changes the listener preference through the
loopback origin. A failed automatic restore leaves the server local and reports the failure
without clearing the saved choice.

`/api/hosting/vscode` is also loopback-only. GET reports `{ available }` for the Linux desktop
Settings action, not whether VS Code is installed. POST accepts `{}` and hands the running origin
to the [bundled extension](../releases/guide.md#vs-code-distribution). A 204 means the editor CLI
accepted the request, not that the user approved it or that the sidebar opened.

The browser gate runs before private routes read state or admit work:

- Every `/api` request, including reads and unknown API paths, requires exactly one
  `X-Urd-Client: browser` header. This non-secret marker blocks ordinary foreign browser
  requests, not native programs; it is not authentication.
- `Origin` may be absent on ordinary local/API routes. If supplied, it must be one exact allowed
  origin; `null`, multiple, foreign or noncanonical values are rejected. `/browser-view/` also
  requires an Origin. There are no CORS grants, credentials or cookies.
- `/api` and callback responses use `Cache-Control: no-store`. Static HTML is also `no-store`;
  hashed `/assets` files are immutable. The gate is not an authorization boundary against a
  trusted local process.

Published builds serve precompressed Brotli or gzip versions of hashed JavaScript and CSS at
the original asset URLs. `Accept-Encoding` selects the representation. If the matching `.br` or
`.gz` file is missing (as in local test builds), the server compresses the response on demand.

`GET` or `HEAD /health` without a body returns 204; a body returns 400. API groups that use
`JsonRequestFilter` reject GET bodies too, but the filter is not a global rule for every route.
Unknown paths are 404 after admission checks; unsupported methods are 405. JSON route groups
validate content type. Kestrel's default body cap here is 128 KiB; [image uploads](../../source/hosting/server/SessionUserImageRoutes.cs)
set a separate limit. Inspect the mapped route before relying on a route-specific status.

## Profile setup HTTP contract

`GET /api/setup` returns whether setup is required and whether provider, model buckets and the
default working directory are configured. The UI saves those through their ordinary APIs and
posts `{}` to `POST /api/setup/complete`; it returns 400 until all requirements pass. Setup is a
profile-level completion marker, not authentication or provider verification. See
[`SetupRoutes.cs`](../../source/hosting/server/SetupRoutes.cs) and
[SetupRoutesTests](../../source/tests/Urd.Backend.Tests/hosting/SetupRoutesTests.cs).

## Session HTTP contract

Route handlers bind HTTP to Core. For execution policy see [sessions](../architecture/sessions.md).
Jump to [preparation](#new-chat-preparation), [receipts](#session-commands-and-reads),
[interrupt and resume](#interrupt-and-queue-resume), [compaction](#manual-compaction),
[tabs](#workspace-tabs) or [events and watches](#browser-event-stream).
Server paths below are relative to [source/hosting/server](../../source/hosting/server/).

| Surface | Code to start from |
| --- | --- |
| Session preparation, messages, receipts, queues, Stop, Continue, edits, snapshots | [`SessionRoutes.cs`](../../source/hosting/server/SessionRoutes.cs), then the `Session*Routes.cs` helpers and [`SubagentRoutes.cs`](../../source/hosting/server/SubagentRoutes.cs) |
| Browser event stream and transcript watch | [`EventRoutes.cs`](../../source/hosting/server/EventRoutes.cs), `SessionEventHub.cs` and `transcript-sync/` |
| Preferences, providers, MCP and setup | `PreferencesRoutes.cs`, `ProviderRoutes.cs`, `McpRoutes.cs`, `SetupRoutes.cs` |
| Files, usage, workspace tabs and build status | `FileRoutes.cs`, `UsageRoutes.cs`, `WorkspaceTabRoutes.cs`, `build-management/BuildRoutes.cs` |
| Browser API shapes | [`SessionClient.ts`](../../source/ui/src/sessions/SessionClient.ts) and the relevant UI client/hook |

### New chat preparation

`PUT /api/sessions/{sessionId}/preparation` reserves the client-generated session ID.
`workingDirectory: null` resolves the default once. `connectionIds: null` means automatic;
`[]` disables delegation and compaction. Exact retries compare the original settings, not
current defaults. A changed request conflicts (409). `GET` returns `prepared` until the
first accepted Send, then `visible`. Closed preparations return 410. `POST /api/sessions`
remains a legacy visible-empty-chat endpoint.

### Session commands and reads

Under `/api/sessions/{sessionId}`, POST to `message-submissions`, `prompt-queue`,
`continuations` or `message-edits`. Read the corresponding receipt with GET at that path
plus `/{submissionId}` for Send and queue, `/{operationId}` for Continue and edits.
For an existing session a missing queue receipt returns 404; a missing Send, Continue or
edit receipt returns 200 with JSON `null`.

`GET message-submissions/{submissionId}/presentation` is a [bounded preview](../../source/backend/harness/sessions/inputs/UserMessagePresentation.cs)
for pending input, **not** a receipt. It returns Markdown blocks, images and `truncated`,
or 404 for a missing or refused submission. The committed transcript remains authoritative.

- The direct Send API still accepts empty or whitespace-only text. The browser and prompt
  queue require text or images. Don't silently change the wire contract to match the UI.
- Upload attachments with `PUT user-images/{imageId}` (10 MiB each). Send and edit accept
  up to eight ordered `imageIds` from this session. On [edit](../../source/backend/harness/storage/messages/MessageEditStorage.cs),
  omitting the field preserves the original attachments; `[]` removes them.
- A Send receipt reports durable admission (`accepted` or `refused`), not a provider delivery
  receipt or completed answer. A prompt-queue receipt means the input was saved to the queue,
  not dispatched. There is no general after-run queue.
- Reconcile uncertain requests with their receipt. Reuse the same client-generated ID and exact
  original payload; changed reuse conflicts. A null receipt, missing response or generic HTTP
  error does not prove the operation was refused or uncommitted. Do not create a second chat or
  silently resend under a new ID.
- `RequestAborted` cancels bounded reads and stream lifetime, not already admitted model work.
- [Activity](../../source/hosting/server/SessionActivityRoutes.cs) is live, not saved history.
  `GET activity?executionId=…` reads the bounded work tree; `POST activity/cancel` rechecks
  ownership. Respect `canCancel`; admission signals a call, not completed cancellation.
- Provider/model selection and client-generated operation IDs are part of a request's original
  contract. A stale preference write or changed operation payload conflicts; read current state
  before retrying. There is no automatic server mutation retry.
- Working-directory changes are allowed only before the first accepted input. The directory is
  not a sandbox. On startup Urd recovers interrupted executions but never replays uncertain tool
  calls; missing tool results remain uncertain rather than being repaired by rerunning effects.

### Interrupt and queue resume

Before an execution ID is available, [address the initiating operation](../../source/hosting/server/SessionOperationRoutes.cs).
Under `/api/sessions/{sessionId}`, POST `{}` to `{path}/{operationId}/interrupt` where `path`
is `message-submissions`, `continuations`, `prompt-queue` or `prompt-queue/resumptions`.
A prompt interrupt holds an undispatched queue or targets the exact admitted generation.

For a known run, `POST executions/{executionId}/stop` with the [expected action](../../source/ui/src/sessions/inputs/Stop.ts)
(`interrupt` or `endPaused`). Use `expectedResumeOperationId` only with `interrupt` and
`expectedInterruptId` only with `endPaused`. A `requested` receipt isn't `settled`; 409
returns a `stale` or `unavailable` receipt. Never retarget a stale Stop. See
[Stop and recovery](../architecture/sessions.md#stop-recovery-and-shutdown).

To release only the matching queue hold, POST `{}` to
`prompt-queue/interrupts/{interruptId}/resume/{operationId}`. Check `released` versus `stale`.
`GET prompt-queue/resumptions/{operationId}` returns the receipt or JSON `null` without
replaying the release.

### Manual compaction

Under `/api/sessions/{sessionId}`, `POST compactions` takes an [operation ID, expected history
revision, model selection and optional focus](../../source/ui/src/sessions/inputs/Compaction.ts).
It returns a receipt or 409 when unavailable. `GET compactions/operations/{operationId}`
returns the receipt or JSON `null`. DELETE with `{}` at the same path cancels only a queued
operation (409 otherwise). Read the [summary](../../source/hosting/server/SessionTranscriptRoutes.cs)
with `GET compactions/{compactionId}?expectedHistoryRevision=…`, not the operation ID.

During [manual compaction](../architecture/context.md#history-compaction), a snapshot can identify
**two** executions. Target input removal (`POST executions/{executionId}/pending-inputs/{submissionId}/remove`)
at `queuedInputExecutionId` when present, and Stop at `unsettledExecutionId`. Don't retarget a
stale command.

### Workspace tabs

[GET `/api/workspace/tabs`](../../source/hosting/server/WorkspaceTabRoutes.cs) returns
`{revision, tabs, pinnedCount}`. POST the revision and `sessionId` with either `pinned` or
`beforeId` (`null` for the end of the group). On 409, reconcile the current layout returned
with the conflict. The host shares arrangement, not [active selection or drafts](ui.md#where-to-save-state).

### Browser event stream

`GET /api/events` opens a transient SSE stream. `connected` identifies the stream and server boot
and advertises optional capabilities. A new stream has no subscriptions. Register open/watched
session IDs with `POST /api/events/{streamId}` when there are tabs to observe, and send an empty
set to clear existing subscriptions. Watched and metrics sets are disjoint subsets of open sessions.
With `initialTranscript: true` in `connected`, the first registration can include the selected
primary's `transcript` watch with membership in `open` alone. A combined child watch still requires
its root in `watched`. Frames may precede the 204 acknowledgement. Without the capability, or for
later selections, use `POST /api/events/{streamId}/transcript` after registration.
Events are live hints, not durable history. On reconnect,
reread saved session IDs and workspace layout, then re-register watches. A changed event means
reread the bounded snapshot/transcript APIs; it does not carry a full transcript. Preserve
standalone `tool-draft` events as well as drafts in frames. Validate the same shape and check
that embedded drafts belong to the containing session.

#### Transcript watch

The browser uses the watch for ordered transcript frames and bounded row/block splices. It can
watch an owned child by registering its primary root. Reload old tabs after a protocol upgrade;
removed legacy transcript routes do not have a query-switch fallback. See
[`TranscriptSyncPublisher`](../../source/hosting/server/transcript-sync/TranscriptSyncPublisher.cs)
and the [transcript architecture](../architecture/transcript.md).

## Data and lifetime

One Urd host owns a profile at a time through an exclusive `urd.lock` handle. Its contents or a
PID do not prove ownership, and the cooperative lease does not prevent an unrelated native
program from opening SQLite. Never delete a live data directory or lock file to bypass it.

Startup explicitly recovers unfinished executions under the profile lease before opening
sessions. Saved pauses are retained; other unfinished work is settled without replaying tools or
provider requests. Normal shutdown checkpoints active trees. Shutdown closes admission, then
awaits Core and HTTP drains without a forced cleanup deadline. A stuck operation can therefore
make shutdown wait indefinitely; failed drain is not permission to dispose the store beneath
uncertain work. See [session stop/recovery](../architecture/sessions.md#stop-recovery-and-shutdown).

## Verification and review

Use `urd test` for the full local suite (Linux x64 with installed dependencies); see
[testing](testing.md) for focused commands and coverage. Hosting tests under
`source/tests/Urd.Backend.Tests/hosting/` use owned fixtures with Kestrel/SQLite. They do not
qualify live providers, every platform's native profile-discovery/lock behavior, arbitrary tool
process termination or all subagent cancellation cases. Windows/macOS package checks are not a
substitute for native IPC/lease qualification.

Useful code map:

- Host composition, listeners and ordered shutdown: `source/hosting/server/Program.cs`;
  argument validation: `ServerOptions.cs`.
- Browser boundary and route-specific request checks: `LocalBrowserGate.cs`, `JsonRequestFilter.cs`
  and `HttpRouteHelpers.cs`.
- CLI grammar and help: `cli/CommandLine.cs`, `CommandCatalog.cs`; profile verification and
  dispatch: `ProfileCommand.cs`, `ProfileOperations.cs`.
- Log writers, CLI reader and delivery limits: [diagnostics](diagnostics.md).
- Hosting and route tests: `source/tests/Urd.Backend.Tests/hosting/`; test process/profile setup:
  `source/tests/Urd.Backend.Tests/support/RunningServer.cs`.
