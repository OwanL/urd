# Architecture overview

Urd is a local-first, single-user agent workspace. One backend owns the profile and does
the work. A browser tab or VS Code sidebar is a client: closing it doesn't stop the server,
cancel a tool or close a chat. File, shell and browser automation target the backend machine.

## Trace a Send

Follow a direct human message through the system. The links point to entry points, not a
second specification of each layer.

| Step | Start in the source | Boundary to preserve |
| --- | --- | --- |
| Submit | [SubmissionCommands](../../source/ui/src/workspace/commands/SubmissionCommands.ts) → [SessionRoutes](../../source/hosting/server/SessionRoutes.cs) | Journal the submission before dispatch. A lost reply isn't a refusal. Check the receipt; only an explicit retry resends. [UI state](../development/ui.md#where-to-save-state) |
| Accept | [PrimarySession](../../source/backend/harness/sessions/PrimarySession.cs) → [SessionInputs](../../source/backend/harness/sessions/inputs/SessionInputs.cs) → [SessionInputStorage](../../source/backend/harness/storage/messages/SessionInputStorage.cs) | Live checks and durable acceptance have different owners. Replaying a receipt doesn't start work. [Sessions](sessions.md) |
| Prepare | [SessionExecution](../../source/backend/harness/execution/SessionExecution.cs) → [SessionContextManager](../../source/backend/harness/context/runtime/SessionContextManager.cs) | The request captures inputs and history. Creating a request isn't sending it. [Context](context.md) |
| Run | [SessionLoop](../../source/backend/harness/execution/SessionLoop.cs) and [SessionExecutionRecorder](../../source/backend/harness/execution/SessionExecutionRecorder.cs) | Save the accepted model outcome before dispatching tools. The run owns outstanding work and cleanup. [Execution](execution.md) · [Provider recovery](provider-resilience.md) |
| Display | [Projection](../../source/backend/transcript-projection/) → [host watch](../../source/hosting/server/transcript-sync/) → [transcript](../../source/ui/src/chat/transcript/) | Streamed previews can be replaced. Durable history is authoritative, not render caches or client state. [Transcript architecture](transcript.md) |

## System boundaries

- **Core** (`source/backend/`, .NET) owns sessions, model requests, tools, settings,
  provider and MCP lifetimes, usage and SQLite storage. Display-only Markdown formatting,
  projection and tool labels live in the same assembly but outside the harness.
- **Server** (`source/hosting/server/`, ASP.NET Core) depends on Core, never the reverse.
  It owns composition, HTTP, event streams, CLI and hosting. Contain operation failures;
  a fatal crash can interrupt all active work. Don't introduce per-agent processes or a
  generic recovery framework without evidence.
- **Clients** share [the Preact workspace](../development/ui.md) with small host adapters.
  Node and Vite are build tools, not a runtime UI server. Clients share tab order and
  pins, not active selection, drafts or reading position. Don't add a second selection
  mode. If revisiting that trade-off, verify the 100-line budget for independent selection
  over mirroring in production code; only a prototype comparison met it so far.
  No TUI is planned. A separate desktop host and startup-at-login policy remain undecided.
- **Dependencies** should solve focused problems. Own the harness rather than adopting
  another agent runtime. Pie is a reference for behavior, not a parity requirement,
  source of UI code or migration source for chats, settings or sign-ins. Bring evidence
  before changing settled behavior, public interfaces or lifetime guarantees.

## Durable data

[UrdStore](../../source/backend/harness/storage/UrdStore.cs) shares one WAL database. One
serialized writer and [up to four lazy readers](../../source/backend/harness/storage/DatabaseReadPool.cs)
allow each read transaction to observe a committed snapshot. Don't hold a read transaction
across network work, waits or unbounded rendering. Automatic checkpoints remain on. Shutdown
drains storage before closing connections.

A returned commit survives process crash and reopen (`synchronous=NORMAL`); uncommitted
streaming output can be lost. This is not a power-loss guarantee or a transaction across
SQLite and the filesystem. Managed images outlive their source files and must remain until
the last referencing session closes. The writer lock also protects vulnerable image reads
and queued compaction reservations. See [schema changes](../development/backend.md#storage-and-migration)
and [profile recovery](../features/profile-secrets.md#migration-and-recovery-limits).

### Storage-owned transactions

Use one transaction per durable decision, not one per user action. Keep SQL and transaction
callbacks inside domain storage classes. They share `Database` for connections, locking,
commit and rollback. For example:

1. `SessionInputs` holds the session lock and keeps the shutdown check valid through the
   write. For Send and Continue it passes the snooze deadline, not a precomputed result:
   snooze can expire while waiting for the writer.
2. `SessionInputStorage` checks earlier decisions and interrupts. The receipt, accepted
   message's execution link and applicable pause change commit together. Return a typed
   result distinguishing a new decision from an exact replay.
3. After commit, the session can register, restore or wake work and publish changes.
   Release a new execution only after unlocking. Failure after commit can't turn
   acceptance into refusal or justify automatically dispatching again.

Enqueue saves a queue position. Steering can attach eligible prompts before the next
request. Scheduled dispatch may also restore a paused execution, so it uses
`SessionInputStorage.DispatchPrompts`. A pending resume can be recorded while cleanup
continues; restart revokes the intent, not its receipt or queued input. Creating a
request and recording its send attempt are separate decisions. Keep provider calls,
tool invocation and notifications outside transactions.

## Access and delivery

Loopback is the default. [Browser-request checks](../development/server.md#http-and-local-access)
are not user authentication. Opt-in LAN is plain HTTP on trusted private IPv4 networks
only. There's no tenancy, pairing or cross-user permission system. Tailscale trust remains
open. Tools aren't sandboxed from the host. [Page automation](../features/browser.md)
doesn't take over the user's mouse; general desktop control isn't delivered and requires
agreement before visible interaction.

Keep subscription sign-in, API keys and local model servers distinct. Manage credentials
locally without a hosted broker. Direct Claude subscription sign-in isn't selected; Copilot
can serve some Anthropic models. Provider access, billing, context window, processing mode
and Urd's budget aren't interchangeable. See
[providers](../features/providers.md) and [usage](../features/usage.md). Prefer the standard
context option where modes differ; an extended-context selector is deferred.

Ship matching [editable source](../releases/customization.md). Builds can fetch dependencies
but must not require a hosted build service. Upgrades are user-invoked; unmodified copies
shouldn't require Git knowledge. Rebuilding doesn't reset profile data; launching a newer
build can migrate it. See the [release guide](../releases/guide.md) for isolated trials.
Prioritize Windows, then macOS, then Linux. Native behavior must match across platforms;
cross-publishing proves only that artifacts can be built.

Measure end-to-end responsiveness under long histories, streaming, large details and
contention. Around 50 direct or 210 nested live agents are workloads to investigate,
not limits or demonstrated capacity. Include WAL, checkpoint, cleanup, memory and CPU
costs, not just SQL timings or acknowledgement latency.
