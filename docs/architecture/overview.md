# Architecture overview

Urd is a single-user, local-first agent workspace, focused first on software development. It keeps
the useful outcomes from Pie without inheriting its accumulated machinery. Pie is a reference for
behaviour and presentation, not a parity checklist or a source of UI code, runtime dependencies or
live data. Keep settled behaviour unless there is a reason to change it; bring evidence and a
recommendation for consequential trade-offs, new public or lifetime contracts, or deliberate
removals. Do not reopen settled decisions without new evidence.

## System boundaries

- **Own the harness.** Do not couple Urd to Pi, Codex app-server, Copilot CLI or another complete
  agent runtime. Reuse focused libraries where they pay their way. If a dependency proves unreliable
  or requires disproportionate glue, reconsider it against real integration evidence, not by
  prebuilding an interchangeable framework.
- **Keep it small and responsive.** Prefer clear state and lifetime ownership over more layers,
  classes or busywork. Keep tests and helpers within the
  [application-source size budget](../development/testing.md). Measure click-to-usable-content, not
  just acknowledgement or SQL time: include cold and warm opens, long transcripts, large lazy
  details, active streaming and concurrent agents. About 50 and 210 live agents are direct and
  nested fan-out workloads to investigate, not caps or capacity guarantees. Verify memory, CPU,
  latency and contention before claiming scale.
- **Use the shared Core.** C#/.NET `Urd.Core` owns the harness (sessions, execution, context, tools,
  provider/MCP lifetimes, settings and usage) and domain-typed SQLite persistence. The same assembly
  also contains display-only transcript Markdown and tool-call labels; the harness supplies guarded
  reads and owns attachment import/lifetime, not display source assembly. ASP.NET Core/Kestrel
  `Urd.Server` depends on Core, never the reverse: it composes the app and owns Minimal APIs, SSE
  and hosting. One backend process is the working default, not a permanent topology. Contain
  ordinary operation failures; a shared fatal crash can interrupt all active work. Do not introduce
  a process per agent or a generic recovery platform without evidence.
- **One backend, several clients.** TypeScript/Preact serves the browser and Windows VS Code
  sidebar, using Vite/npm for builds rather than a Node server at runtime. Reuse presentation with
  small host adapters; no TUI. A separate desktop UI host remains open. Clients attach to the same
  backend. File, shell and desktop operations target the backend machine. Closing a client leaves
  the backend running; explicit Stop or backend shutdown is separate. The Windows tray exposes
  address, Open, Stop and **Open in VS Code**. The latter opens the sidebar and installs the bundled
  extension if absent, without requiring the Marketplace. See the [release guide](../releases/guide.md)
  for copy selection and profile restrictions. A startup-at-login policy is not selected.
- **Keep client-local state cheap.** Independent session selection across hosts is worthwhile only
  if it adds at most 100 implementation lines versus mirrored selection; a synthetic comparison met
  that bound, but verify the complete production integration. Do not implement both as modes.
  Separate unsent drafts are the working default; cross-client draft handoff is not required.

## Durable storage

The profile database uses WAL: one serialized writer and up to four lazily opened read-only
connections. A read transaction observes one committed snapshot, including when writes commit
before the read finishes. Operations that validate and mutate durable state use the same writer
transaction; session and execution locks still order admission and publication. The writer lock
also protects queued compaction reservations and reads of image files that session closure could
unlink. SQLite's automatic checkpoints remain enabled; read transactions must not span network
work, waits, or unbounded rendering. Shutdown drains storage before closing the connections.

### Storage-owned transactions

Use one transaction per durable decision, not one per user action. `UrdStore` exposes domain
storage classes. Each groups related checks and writes into a complete operation. They share
`Database` for connections, locking, commit and rollback. Keep SQL and transaction callbacks
inside storage. No common storage base class or generic repository is needed.

For example, [session input](sessions.md#session-loop) crosses two boundaries:

- `SessionInputs` holds the session lock, checks live state and keeps the shutdown check valid
  through the write. For Send and Continue, it passes the snooze deadline rather than a fixed
  decision: the snooze can expire while waiting for the writer.
- `SessionInputStorage` checks for a saved decision and any earlier interrupt. It saves the
  receipt, the accepted message's execution link and any applicable pause change together.
  It reuses `UserMessageStorage`, `PromptQueueStorage`, `ContinuationStorage` and
  `ExecutionPauseStorage` for the operations they already implement.

Return a typed result distinguishing a new decision from a replay. An exact retry returns
its original receipt without starting work or resuming a later pause. After commit, the
session can register, wake or restore an execution and publish changes. Release a new execution
only after unlocking. A failure after commit does not turn acceptance into refusal.

`PromptQueueStorage.Enqueue` saves a place in the queue. When steering a running execution,
the queue can attach eligible prompts directly before the next request. Scheduled dispatch
uses `SessionInputStorage.DispatchPrompts` because it may also restore a paused execution.
`SessionInputStorage.Continue` can record a pending resume without releasing the pause during
cleanup. Restart revokes that intent, not its receipt or queued input.

Creating the next request assigns its inputs and captures history together. Recording the
send attempt is a separate decision. Keep provider calls, tool invocation and notifications
outside transactions. The [execution writer](execution.md#session-execution) guards writes
for its execution and publishes only saved changes.

## Access and delivery

Deliver same-machine browser use first, then LAN, then Tailscale. Local access trusts programs
already running on the backend PC, not arbitrary browser origins. Loopback and strict
browser-request checks are the defaults, with no Urd account, device pairing or remembered-browser
approval. Opt-in LAN is unauthenticated plain HTTP on private IPv4 for trusted networks only.
Tailscale transport and application trust remain open; no shared hosting, tenancy or cross-user
permissions. See [server access](../development/server.md) for the implemented boundary. Tool
execution is not a sandbox. Keep both [website automation](../features/browser.md), which works
without taking over the user's mouse, and desktop control for UI outside a page. Desktop control
still needs implementation and platform qualification; get agreement before visible desktop
interaction unless already requested.

Keep subscription sign-in, API-key access and connections to local model servers. Popular
subscription access is intended, not a requirement to support every vendor/model. Direct Claude
subscription sign-in is not selected; the current Copilot route can serve Anthropic models, while
standalone Anthropic API support is not delivered. Sign in directly, using locally managed
credentials and focused auth libraries rather than a hosted identity broker. Provider capabilities,
billing and sign-in qualification are separate; see [providers](../features/providers.md). Prefer the standard context option when a provider documents
distinct modes; an extended-context selector is deferred. Advertised window, processing mode, Urd's
budget and pricing are different facts, not guesses from the model name.

The platform rollout prioritizes Windows, then macOS, then Linux, separately from client-host
choices. Cross-published artifacts do not establish native platform acceptance.
Verify the complete workflows on each platform: host and remote access, credentials, process/browser
ownership, portable launch and local source build. Target runtimes and filesystems must qualify
single-owner locking; a successful Windows/NTFS check does not establish Unix advisory-lock
behaviour. Public delivery, platform versions, desktop host/host reuse and representative resource
and build costs remain open.

Ship matching editable source and build instructions with distributables, including modified source
in custom packages. Local builds must not require a hosted service; obtain declared prerequisites
automatically where practical, but offline, zero-prerequisite builds and bundled caches are not
promised. Editable copies live in writable folders; normal launches share the OS per-user profile,
separate from source, generated outputs and distribution inputs. Explicit isolated profiles or
absolute data roots are required for trials. Rebuilds do not reset data. Upgrades are user-invoked:
unmodified users should need no Git knowledge, and modified users can install a new copy alongside
the old without changing its source. Installation does not upgrade the shared database; launching
a newer build can, so supported migrations and profile ownership apply. Hot reload is optional;
no automatic updater, required Git workflow or conflict-resolution UI. See
[release guide](../releases/guide.md) and [customization](../releases/customization.md).

## Durable data

Do not import Pie chats, settings or sign-ins. Preserve Urd's own data. Per
[the repository policy](../../AGENTS.md), schema **36** is the baseline, including development
builds. Bump every later durable schema change, migrate automatically before using the data and
leave the previous data recoverable on failure. No pre-36 migrations, downgrades or reset fallback.
Verify migration and failure recovery on owned profiles, never live data. Browser-persisted UI state
instead discards incompatible versioned state.

One SQLite database stores transcripts and metadata; managed image bytes are files with stable
stored references. Retained bytes do not depend on the source files remaining in place. Serve or
project them explicitly, and clean up only when no retained session references them. Prefer narrow
domain transactions over an ORM, generic persistence API or separately coordinated transcript
payload store. Returned SQLite commits survive process crash/reopen (WAL with `synchronous=NORMAL`); uncommitted streaming output can be lost. This is not a power-loss or file/database atomicity
guarantee. Workload qualification still needs representative WAL/checkpoint/cleanup cost, sustained
contention and end-to-end session loading. See [backend storage](../development/backend.md),
[session recovery](sessions.md#stop-recovery-and-shutdown) and
[transcript](../features/transcript.md).

## Owning references

- [Sessions](sessions.md): admission, lifetime, delegation and communication.
- [Execution](execution.md): request and tool loops, process ownership, MCP and public web tools.
- [Context](context.md): discovery, pruning, prefix stability and compaction.
