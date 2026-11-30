# Backend development

The current [test scope and hard size budget](testing.md) describes retained coverage;
checkpoint totals are historical, not the current suite size.

Core remains an ASP.NET-free .NET library. The [local Server](server-development.md)
composes it with the shared SQLite store and provider manager. The current flow includes
saved-primary-ID discovery, durable Send decisions, safe-boundary steering, addressed
Stop, bounded snapshot/history/content reads, known-not-sent discovery and graceful
shutdown. The browser workspace is implemented and served as static assets by the Server.

`UrdStore` owns the shared database, currently schema 51. It records whether a request
started sending and pages inputs known not to have been sent, so users can retrieve
and explicitly resend them. Snapshots stay slim; transcript metadata and
content use separate bounded reads, and reported usage is persisted per request. Session snapshots
expose `WorkingTime.CompletedMilliseconds` for settled intervals, `StartedAt` for an active run, and
`HasUnknownDuration` after interruption. `StartedAt` begins at admission, so the interval includes
waits, tools and compaction. Recovery preserves completed time without counting host downtime;
history edits retain the session total. Provider
settings are available in the browser workspace, and production sessions borrow clients from
`ProviderManager`. See [provider management](provider-management.md) for connection and
credential behavior.

A fresh/version-0 database creates all current tables and indexes in one transaction and starts
with setup incomplete. Schema 36 is the [durable-data baseline](../AGENTS.md) and upgrades to
schema 37 by creating the setup-completion table and inserting its completion marker in the same
transaction as the version change;
existing profiles therefore bypass first-run setup. Schema 38 adds closed-session usage summaries
and keeps sender attribution in a recipient's history without requiring the sender session to exist.
Schema 39 adds nullable `sessions.owning_request_id` for exact subagent-request attribution. It has no
foreign key because request/transcript identity is independent of transcript retention. Existing
sessions keep a null request identity; migration does not infer or backfill one. The partial unique
index enforces exact `(parent_session_id, owning_call_id, owning_request_id)` associations while
allowing legacy null identities, and a narrow partial `execution_tools` index supports lookup of
started `subagent` calls. Legacy lookup is allowed only when it identifies one candidate; ambiguous
associations remain unresolved, and history edits must not trigger a later legacy resolution.
Schema 41 adds session-owned user images and ordered per-input image references. Image bytes live
in the profile’s content-addressed image directory, not in SQLite. Schema 46 can reserve one
conversation execution behind a running manual compaction, while retaining the one-active-run
constraint. Existing runs remain unchanged. Schema 47 adds the GitHub Copilot connection route,
preserving saved provider data and dependent model settings. Schema 48 adds nullable model favorites
to preferences without changing existing values. Schema 49 distinguishes explicit family overrides
from family values stored only to accompany learned model capabilities. Schema 50 indexes
references to execution requests from tool completions and compactions. Schema 51 indexes
references to execution runs from queued-after-compaction runs and saved inputs. These indexes
avoid repeated scans of unrelated history when closing a chat. The upgrades do not close existing
sessions. The current build rejects unsupported versions and does not remove or reset databases.
Every later durable schema change must register its SQL step in `DatabaseSchema` and bump the
version, including for development builds. On startup, `DatabaseMigrations` applies required steps
and records the new version in one SQLite transaction. Steps must not manage their own transactions,
change the version, or modify sidecar files. A failed upgrade leaves the prior schema and data
recoverable. Unsupported databases are refused without a reset or downgrade.

Requests have only known not-attempted (1)
or attempted (2) provenance; transcript user entries require request links and receipts
require their original model selection. Empty sessions still have no selection.
Storage uses `response_id`/`response_final` and request-global chunk indexes.

## Send-attempt placement and uncertainty

Accepted input stays pending through client/context preparation. Immediately before
`IChatClient.GetStreamingResponseAsync`, the session awaits `StartRequestAsync`, which
commits the attempted marker and promotes that request's assigned inputs into transcript
user entries. This is the local send-attempt boundary, not proof of provider delivery.

If saving the marker fails, the failure escapes ordinary provider-error handling: the
execution remains unsettled/fenced for attention, continuation stops, and the provider is
not called. After a committed attempt, failures retain the placed input and any committed
partial output; the input is not automatically requeued or resubmitted. Exact receipt
retries return the original decision and do not start a replacement execution. Explicit
resend of a positively known not-sent input is a separate operation with a new submission
identity. Model-exchange recovery is separate from input submission. A confirmed rejection or a
ChatGPT socket drop before streaming starts can retry inference without starting a new execution
or redoing any tool effects. A socket drop does not guarantee that the provider missed the first
attempt. See [shared model requests](provider-management.md#shared-model-requests).

The current `SendAttemptPlacementTests` cover eager-provider visibility after preparation,
pre-attempt and post-attempt failures, Stop during preparation, exact receipt idempotency,
and marker-commit failure fencing with no provider call. These are representative boundary
cases, not exhaustive race/failure coverage; [testing](testing.md) owns the current retained
test scope.

## Starting context

Built-in guidance has exactly three fixed C# types under `context/guidance/`:
`SharedAgentGuidance`, `PrimarySessionGuidance` and `SubagentSessionGuidance`.
`StartingContextBuilder` emits shared guidance, the applicable role guidance, scoped
discovered documents, selected skills, then runtime environment context, in that order.
The environment ends with the snapshot timestamp so session-specific content follows
reusable guidance and skills. Existing saved snapshots retain their original order.
`SelectedSkillsContext` under `context/runtime/` renders selected skills. Composition is
explicit: there is no `StartingContextContribution` abstraction, reflection-based
discovery or configurable guidance registration. Built-in guidance bypasses pruning.
This composition cleanup does
not change pruning behavior or context-boundary snapshot activation. `RequestContextEstimate`
is execution-owned under `execution/`, not part of context guidance.

`InstructionResourceDiscovery` loads eligible agent-facing Markdown and skill metadata
from the working directory and descendants, independently of Git, and adds packaged skills.
Ordinary documentation and other harnesses'
configuration are not instruction candidates. Document candidates include full text; skills
remain name/description/path references with on-demand bodies. A shared, path-only SQLite
catalog is stored beside the session database at `<DataRoot>/urd.sqlite.instructions.sqlite`;
it is retained across restarts and serves last-known paths immediately while a single-flight
reconcile scan runs in the background. Active roots are watched and reconciled incrementally.
If watching is unavailable or coverage is lost, last-known rows keep being served while
reconciliation runs; roots whose watcher is unavailable settle after one reconciliation. A
caller cancelling its wait does not
cancel shared scan work. The bundled scanner is fd v10.3.0, resolved from the backend layout,
not `PATH`. Unknown/remote mount traversal fails closed. Checked-in scanner binaries cover
Windows, macOS and Linux x64/arm64 targets; published-layout and end-to-end verification
has not been established for every platform.

At a fresh session's first prompt, and the first request after successful compaction,
`StartingContextBuilder.PrepareAsync` runs three independent, parallel selections over
unprotected tools, skills and instruction documents. If the catalog omits an explicitly
protected project file, preparation checks that path directly under the same directory,
ignore, mount, link and opened-file rules. It does not wait for a partial or stale scan
to finish or search for missing optional files. `StartingResourcePruner` validates
kept IDs and retains the original resources in source order. File candidates are grouped by
directory with short model-facing IDs; unknown and duplicate returned IDs are ignored.
On ordinary category failure, skills and instructions retain only protected resources,
while tools retain all candidates; successful siblings still apply. Confirmed
instruction-context overflow retries instruction selection with the largest unprotected files
omitted first (by UTF-8 body size) and surfaces a cumulative warning. Subagents prune only
skills: they inherit tool names and instruction paths from their parent's active snapshot,
or from their own after compaction (see the [pruning plan](pruning-plan.md)). Stop cancels and
joins preparation instead of falling back. Core tool
protections are defaults, not mandatory; running background tools gain runtime protection
after compaction.

Exact ordered instruction/tool snapshots are activated per initial/compaction boundary
in `session_starting_context`, atomically with request-start and user-message placement.
Compaction alone starts no selectors. Planning reads the active context without discovery
or selection. Ordinary requests, model/preference changes and reopening reuse the saved
snapshot. Current tool availability/declaration compatibility still govern invocation.
Primary execution is integrated; tested subagent composition adds no delegation runtime.

A separate first-message-only `TitleGenerator` runs alongside pruning and may outlive
main responses without blocking their requests/output. It validates 1–25 Unicode scalar
values, including spaces, and permits one correction. The guarded title claim
prevents retries on later messages/reopen; title metadata is published independently.
Its work remains owned/joined before execution settlement.

For primary chats, `ModelSelector` resolves each prepass purpose through its configured
bucket or exact provider/model override. All four choices default to Small. Configure mappings
in Settings → Model buckets and primary-chat choices in Settings → Prepass. Subagent prepass
calls resolve from the child's assigned bucket under the primary chat's live delegation provider
scope. If no model resolves, skip the call with a warning; never fall back to the main model.
Selection failures retain only protected skills and instructions, but retain all tools. For an
unavailable or failed title, use the first prompt normalized and truncated to 25 characters;
keep the placeholder if no text remains. The instruction context-limit retry above does not change selection.
Auxiliary conversations use isolated durable histories and
only the supplied `read`/`bash` exploration capability set. See the [pruning plan](pruning-plan.md)
for the fresh/manual/automatic input contract and evidence limits.

## Steering removal and manual Continue

Pending steering previews expose `CanRemove` until their request is claimed.
`RemovePendingInputAsync(executionId, submissionId)` removes only that unclaimed delivery,
without stopping the execution, changing its Accepted receipt or creating a not-sent warning.
A delivery race returns false. Stop still cancels active work and retires pending steering.

`PrimarySession.ContinueAsync` admits one idle, input-less execution against the exact
history revision and last execution. Its frozen model and operation identity are durable;
exact retries and receipt reads never restart it. Empty, active, stopping or fenced sessions
are ineligible. There is no automatic Continue or general after-run scheduler.
Continue omits a failed, cancelled or dangling final assistant message from model context
only; earlier failures, completed replies and paired tool results remain. The saved omission
survives later requests and reopening without changing the visible transcript or invoking
historical tool calls. Ordinary sends and compaction do not create omission decisions.

## Context meter

The session snapshot reports `measured`, `estimated`, or `lastMeasured` context usage.
For recognized text models (including Sol 6.2), the meter uses the latest completed request's
reported input plus output when the checkpoint is compatible. It tokenizes only newer messages,
including results from tool calls made by the checkpointed request. A history edit, compaction, continuation omission
or incompatible model can invalidate this checkpoint. Without one, the meter estimates the full
prompt. Observable output is added in batches, including Responses tool-argument deltas.
Counting runs alongside inference, outside the session lock. It samples large text and bounds
structured JSON work. New images and unsupported representations can leave the last measurement
in place. Provider framing, encrypted reasoning and changes in the tools offered are not counted
exactly.

Estimates are in-memory, scoped to one send attempt, and do not affect provider usage,
accounting or compaction. Session notices keep the browser up to date without polling or
saving per-chunk estimates. A terminal provider count replaces the estimate once committed.
A bounded lookup can hold a prior count while the next send prepares or after a Stop with
no usage; measurements from before a history edit, compaction, or an incompatible model
are not substituted. The browser marks estimates with `~`. Live accuracy against real
provider usage is not established by synthetic stream tests.

## History compaction

Model settings and frozen selections carry an optional positive `ContextWindow`; unknown limits
still allow Send. Exact-ID defaults are restricted to trusted provider identities. Before model
requests, threshold preparation may summarize older history through the shared request-only
`IChatClient`. Manual, threshold and overflow summaries use the configured Small bucket,
filtered by the primary chat's current provider selection. If a candidate is rejected before
output because its connection or grant is unavailable, compaction can try the other eligible
Small assignments. It uses the session model only if no eligible Small model works and the
session model's provider is permitted. The summary request uses the selected model's reasoning
effort, subject to the same provider rules as chat. Compaction does not switch on ambiguous errors
or after output. If all candidates are unavailable, threshold compaction sends the original context;
manual and overflow compaction report the failure. This does not change the conversation model or
its compaction trigger. A classified context-window rejection permits one compact-and-retry only if the
rejected request produced no output (including buffered output) or tool calls. Generic HTTP
failures and a failed summary do not trigger it. Compaction never replays tools.

`PreferenceManager.Read()` supplies a typed immutable snapshot. The shared store lazily caches the
preferences row, serializes updates, and publishes a new snapshot only after persistence succeeds;
reads do not repeatedly query SQLite. Add typed fields to `UserPreferences`, persist them through
`PreferencesStorage.Update`, and validate changes in `PreferenceManager`; consumers receive values
rather than callbacks per setting. Working-directory fallback still applies when a new session is created.

Each compaction check reads one current snapshot, so changing `CompactionTriggerTokenCount` applies
at the next check, including within an existing execution. The default trigger is 150,000 tokens,
including for models with unknown limits. An explicit count replaces that default. For known windows,
the effective trigger is capped at the window minus one fifth of its size (up to 16,384 tokens of
headroom). Compaction is considered when usage exceeds the effective trigger. The retention target
is the smaller of 20,000 tokens and half the effective trigger. Cuts prefer whole turns, then safe
assistant continuations; never split a tool call from its result. If needed, keep an oversized latest
turn intact while summarizing older history. If there is no safe cut, do not compact or retry.

`CompactionPrompt` asks for a structured summary: goal, constraints, progress, decisions, next
steps, critical context and cumulative files read and modified. It builds on the earlier summary,
omits native payloads and reasoning, and bounds tool-result text. Tool output and quoted user
content are data, not instructions. Summary output is capped at 8,192 tokens or one quarter of a
known window, whichever is smaller. The ChatGPT route cannot accept a provider output cap; local checks for completion,
size (32,768 characters) and context reduction still apply. Usage anchors estimates where available;
the text fallback is heuristic, not a tokenizer count.

The harness snapshots a background-call appendix before summarizing. It retains the full stored
arguments, tool name, request ID and call ID for running calls, completions awaiting delivery and
calls whose completions are in retained history. The appendix is rebuilt from storage on each
compaction and counts toward estimated context, not the generated-summary output limit.

Successful summaries and metadata-only markers commit together in `session_compactions` and
`execution_messages`, scoped to the current history revision. Context reads apply the saved boundary
without rewriting the original transcript. Manual compaction starts its own execution when idle;
while an execution is active, the server can accept one in-memory queued request and starts it after
execution cleanup and any waking question run. The queue is not replayed on reopen and is invalidated
when the session is fenced or its history revision changes. Stop addresses the current execution and
does not cancel an independently queued compaction. The server rechecks history when queued work
starts; a no-op, failure, cancellation or stale attempt does not advance the boundary.

Send during automatic compaction follows the usual steering path. During manual compaction, the
first accepted prompt reserves a conversation execution with the active model and later prompts
join it, up to eight nonterminal deliveries. The prompt receipts and queue commit together. The
same transition that settles compaction activates the conversation before other work can start.
It uses the last usable context if compaction was a no-op or the summary failed. Stop retires the
queued prompts as not sent; shutdown and startup recovery never replay them. The
[server guide](server-development.md#session-http-contract) owns the wire contract; the
[browser guide](browser-development.md) describes the control.

## Naming and structure cleanup

Core and HTTP now use **user message submission / acceptance / session execution**:
`UserMessageSubmission(SubmissionId, ExpectedHistoryRevision, Text, LlmSelection?)` and
`UserMessageReceipt(SessionId, Submission, Acceptance, RefusalReason, ExecutionId)`;
`MessageAcceptance` and `MessageRefusalReason` retain the existing enum values/meanings.
`ReadUserMessageReceiptAsync(submissionId)` reads the retained receipt or null.
Execution identities are `ExecutionId`, including `StopReceipt`, `SessionExecutionResult`
and `MessageRef`; snapshots use `UnsettledExecutionId`.
This is a breaking vocabulary change, with **no legacy aliases**. At that checkpoint,
saved IDs, revisions, SQL identifiers/schema 5, decisions and exact-retry semantics were
unchanged. [Server](server-development.md#session-http-contract) records the wire contract.
Historical verification included raw HTTP assertions for the renamed JSON members and
rejection of legacy routes/required field names, alongside retry, reopen, migration, Stop
and bounded-read checks.
`SessionSnapshot` is now the single snapshot shape. `SnapshotReader.ReadPersisted` supplies
stored facts with a conservative admission fence; `SessionBase.ReadSnapshotAsync` uses
`SessionStatus` to apply live admission/Stop rules under the shared session lock before
returning an immutable view. The separate stored snapshot and duplicate field mapping are removed. The private
settlement bookkeeping pair is a named tuple, and shared tool JSON validation lives in
`StorageText`, rather than making LLM response storage depend on tool storage. Other storage
classes remain separate by responsibility; no lifecycle or schema redesign accompanies this cleanup.

## Markdown rendering

`source/backend/markdown-rendering/` owns transcript formatting outside the harness;
both remain in the `Urd.Core` assembly. The harness supplies content reads, not
Markdown types or source assembly. `MarkdownParser` produces a `MarkdownRenderIndex`, `MarkdownPageReader`
serves bounded forward/backward pages and manifests, and `MessageMarkdownScheduler`
coordinates source capture, queued parsing and two BelowNormal lanes (one large, one
small). `MessageMarkdownLease` keeps a generation readable during handoff; pinned
generations and leases still count against explicit cache budgets. Explicit limits
remain required. `MessageMarkdownService` resolves exact positioned text entries and
returns independently owned public leases. `MarkdownRenderJson.Options` is the shared,
immutable wire-size contract. Normal Server startup maps the page-scoped HTTP bridge
alongside the session-event routes. `Program` composes its service and routes; the parser,
scheduler, leases and bounded rendering types remain owned by
`source/backend/markdown-rendering/`. SSE disconnect cancels pending opens and releases
delivered leases. Shutdown drains the service and HTTP requests before disposing their
shared storage.

## Checkpoint scope

- `SessionManager(store, createChatClient, AgentToolSettings? toolSettings = null, PreferenceManager? preferences = null)` passes the
  borrowed store and client factory to canonical session handles. `PreferenceManager` owns the typed
  working-directory preference; new sessions save it or the host fallback, while existing sessions
  retain their saved directory. Optional tool settings enable the generic read/write/edit/bash catalog
  plus list/cancel-pending controls independently of the selected directory. Each chat owns its shell
  processes; file mutations share the manager's ordering queue. The factory receives the frozen
  selected connection binding. Constructors start no work.
- `PrimarySession.SubmitUserMessageAsync(submission)` returns a durable acceptance/refusal receipt,
  not an LLM answer. Acceptance and execution identity commit together. Exact retries return
  the original decision; neither lookup nor retained acceptance starts work. Refusal fences delayed originals.
  Changed-submission reuse throws `UserMessageConflictException` with its `SubmissionId`, so HTTP can distinguish
  conflicts from shutdown or uncertain failure without parsing exception messages.
- `SessionBase` owns identity, admission and execution lifetime under its guard. It coordinates composed
  flow owners that share that guard: `SessionInputs`, `MessageEditing` and `ManualCompaction`
  (`sessions/inputs/`), `QuestionDelivery` (`sessions/agents/`) and `ActiveExecution`, which owns the
  current driver, its stop drain and finish wait. Each atomic admission or settlement transition still
  completes in one guard hold. `SessionManager` composes `SessionRegistry` (live handles and the shutdown
  fence), `SubagentRuns` and `AgentRecipients`. `SessionTranscript`,
  exposed as `session.Transcript`, owns history/content, positioning and bounded raw-source reads.
  Markdown source assembly belongs to `MessageMarkdownSourceReader`, outside the harness.
  Each execution captures one immutable `ExecutionIdentity` (session, execution, history revision)
  at admission and owns its own `SessionExecutionRecorder`. Guarded request/tool progress writes
  carry that identity through storage, rather than rereading the session's current revision or
  accepting an execution ID on every call. Admission, Stop and storage checks still decide whether
  writes are allowed; a retained recorder cannot write into a replacement execution. Each execution has one `SessionExecutionDriver`,
  which uses the same guard for continuation, background waiting and settlement coordination.
  The session retains the driver task for shutdown to join, even after saved settlement clears
  the active execution. `SessionStatus` projects live state and caches observed stored status facts;
  `SessionNotifications` owns observer delivery and change versions. The session decides when to publish.
  `SessionExecution` owns LLM streams, tool invocation and the execution's Stop source, with
  sequential request phases outside the guard; a request-local
  `LlmResponseWriter` owns bounded UTF-8 batches and their flush deadline.
- Public `SessionBase.RequestStopAsync(Guid executionId)` returns `StopReceipt(ExecutionId, Status, Outcome)`:
  `Requested` acknowledges committed Stop intent/steering retirement, not completed cancellation;
  `Settled` carries the saved outcome; `NotFound` includes wrong-session IDs; `Unavailable` means
  an unresolved saved execution is not locally owned. Empty IDs are invalid. Retries report current status,
  so Requested can advance to Settled; stale Stop cannot affect a replacement.
- Stop initiates cached asynchronous cancellation under the guard even if its save fails.
  The driver, not the public/HTTP caller, joins callbacks outside it before settlement.
  Replacement requires LLM/tool cleanup, successful callbacks and saved settlement.
  Callback failures or an unexpected missing claim/settlement fence the execution; they do not retry it.
  Failed Stop persistence fences admission and fails the request without a false durable acknowledgement.
  Local `IsStopping` also blocks output, successful request completion, claims and tool starts;
  actual tool results may still be saved. Snapshots merge local Stop intent for owned unsettled work
  with stored Stop state; this observation is not a durable acknowledgement.
- A distinct busy Send defaults to durable steering in the live owned execution, within a limit of
  eight nonterminal input deliveries. Pending inputs join the next request as separate user
  messages in admission order, after any tool results. A claimed request is never mutated.
  Pending steering also continues after a successful no-tool response at the safe boundary.
  Claiming the next request or settling happens under the same guard, so racing admission cannot
  strand accepted input. Capacity, revision and Stopping refusals remain durable decisions.
- Configured tool batches are authorized only after successful response completion and provider cleanup;
  up to 16 calls launch in emitted order and run in parallel. Foreground calls join before
  continuation; `background: true` calls retain a stable direct placeholder and remain owned
  through cleanup and result save. Dependencies require separate replies or a chained shell command. Bounded reads
  protect display paths rather than imposing a 16 KiB tool JSON write cap.
  Ordinary argument/execution errors become feedback and do not cancel siblings. Such errors do
  not guarantee no effects. Core-owned result encoding, persistence or cleanup faults fence
  uncertain work instead of becoming ordinary tool errors. Saved results retain text, inspection
  details and content-addressed processed image bytes; the selected model's explicit image flag
  filters only outgoing context. Reported usage remains unknown when the provider omits it.
- Background completions commit atomically with results, are claimed before steering at a safe
  request boundary and appear as distinct compact transcript rows. Model-facing completion text
  uses one plain `Results from background <tool> call, ID: <call ID>` header followed by the raw
  result; failures and cancellations are identified in the header, while success is implicit.
  Completions remain untrusted tool output, with images included only for image-capable selections.
  A tool-free reply with pending calls enters `waiting`; input or completion wakes the same driver.
  Stop and terminal provider failure cancel/join owned calls; completed-shell survivors remain chat-owned.
- Stop retires pending deliveries without rewriting Accepted receipts or automatically carrying
  them into another execution. This also applies to prompts queued during manual compaction.
- Public snapshot, history, not-sent and content reads expose committed state without starting
  work; cancelled reads do not cancel execution. Opening a store alone leaves orphan executions
  fenced. The host explicitly recovers under its data-directory lease: close interrupted work,
  preserve saved results, record unknown effects and permit later deliberate input, never replay.
  Live persistence/cleanup failures remain fenced until that host recovery.
- `SessionManager.ShutdownSessionsAsync(waitCancellation)` fences creation/lookup/listing and input on every
  held handle, then stops and drains owned executions through cleanup and saved settlement. Concurrent/repeated
  calls join one retained outcome; cancellation abandons only the caller's wait, not shutdown. A failed
  Stop write still triggers local cancellation and draining, and the shutdown failure remains visible.
- The caller gates/drains external operations before disposing the borrowed store/client. Handle reads
  and retained receipts remain available during shutdown; new inputs receive durable Stopping refusals.
  After draining executions, shutdown kills each chat's remaining shell descendants. Ordinary Stop
  preserves descendants deliberately retained by completed shell calls. Shutdown does not close
  saved conversations, recover orphan executions or shut down the host itself.
  Cancellation callbacks may reenter reads/admission, but must not await shutdown or their own settlement.
- Settlement waiting remains internal; public snapshots observe stopping and saved settlement.
  Unowned orphan Stop does not mutate/recover/replay the execution or fabricate settlement.
  Content reads expose user/assistant text; history pages also expose bounded tool-entry status
  and names, but not tool arguments or results. An admission receipt is not completion.
- Normal terminal close/reopen is tested without replay. Opening the store alone leaves nonterminal
  rows fenced; host startup records interrupted work before admitting later deliberate input.

Earlier Stop and steering checkpoints used real SQLite and HTTP with held callbacks/cleanup,
uncooperative fake tools, immutable receipts, stale/wrong-session Stop isolation, unowned
orphans, lost acknowledgements, rollback, local cancellation after failed saves, and safe-boundary
continuation. Those are historical results, not current suite totals or coverage claims.
No real-process or subagent termination qualification is implied. Review
`sessions/SessionStopTests.cs`, `storage/execution/StopStorageTests.cs` and
`hosting/SessionStopRoutesTests.cs` under `source/tests/Urd.Backend.Tests/` for retained
representative cases. Full bounded-descendant ownership/join requirements remain in
[architecture](ARCHITECTURE.md) and [session design](session-design.md). Functions must honor
cancellation and join their owned work; Stop neither undoes effects nor forcibly kills
arbitrary in-process functions.

### Earlier checkpoints

Earlier feature checkpoints covered concurrent clients, exact retries/reopen, transactional
rollback, Unicode-safe streaming, cleanup and persistence failures, bounded content/listing
reads, Stop/shutdown races, steering and real HTTP behavior. Their test totals and several
intermediate feature descriptions no longer describe the current suite. See
[the current test scope](testing.md) for retained coverage owners and deliberate reductions.

## Saved-primary-ID discovery

`SessionManager.ListPrimaryIdsAsync(string? cursor = null, CancellationToken cancellationToken = default)`
returns `SessionIdPage`: at most 60 IDs,
newest-created first, including empty chats and retained unsettled chats. It takes the existing
manager guard, rejects shutdown and reads storage without creating/caching handles, reading
history, starting execution or changing persisted state. Cancellation can abandon the guard
wait or precede the synchronous read; it does not promise SQLite query interruption.

Core owns the opaque string cursor (positive Int64 ordinal encoded as invariant decimal).
Clients copy it unchanged. One indexed query reads at most 61 rows; a lookahead yields
`NextCursor` from the last returned row, otherwise null. Continuations use `ordinal < cursor`,
not a boundary-ID lookup or offset. Boundary deletion does not invalidate paging; new creations
stay ahead of continuation pages. Each query observes committed state, not a frozen multi-page
snapshot; refresh the first page to discover new chats. No total count or configurable limit.

`session_creation` stores an AUTOINCREMENT ordinal and unique session-ID foreign key
with cascading metadata cleanup. Identity and ordering metadata insert atomically in the existing create transaction; handles are
returned/tracked only after commit. Ordinals are not reused after deletion; gaps are harmless.
Final session closure removes the corresponding listing entry in the same transaction as its history.

GET `/api/sessions?cursor=...` exposes the page through the existing local gates/no-store/no-body
GET rule; see [Server](server-development.md). The first page also looks up one saved selection
by global run ordinal, from a human-initiated primary run or explicit Continue. It does not open
sessions or write a model preference. The browser uses IDs to reconcile saved chats; transcript
history and content have separate bounded reads. An ID proves neither usability nor stopped work.
Listing cannot associate a returned ID with a lost create acknowledgement or justify automatic
create retry.

`SessionListingStorageTests` covers atomic creation, preserved evidence,
paging across inserts/reopen/deleted boundaries and ordinal nonreuse. Session and HTTP coverage
checks no handle hydration/replay, cancellation, gates and storage failures. These qualify ID
discovery, not activity tracking or a complete summary API.

## Read contract and incremental review order

1. [SessionState.cs](../source/backend/harness/sessions/state/SessionState.cs) and
   [Messages.cs](../source/backend/harness/sessions/transcript/Messages.cs) — detached records; shared
   `SessionExecutionResult`/`ExecutionOutcome` in [SessionExecutionResult.cs](../source/backend/harness/execution/SessionExecutionResult.cs)
   are public, not duplicated. `ExecutionOutcome` describes an LLM request attempt, a tool invocation
   or a whole session execution; a successful request/tool does not imply settled execution.
2. [SessionBase.cs](../source/backend/harness/sessions/SessionBase.cs) — receipt/not-sent reads and live
   snapshots; [SessionStatus.cs](../source/backend/harness/sessions/state/SessionStatus.cs) projects snapshot/status
   facts. [SessionTranscript.cs](../source/backend/harness/sessions/transcript/SessionTranscript.cs) owns history,
   content and transcript positioning. Content-extent capture and revalidation use the existing
   session guard; bounded segment reads release the database lock before decoding. The separate
   Markdown source reader owns assembly outside both guards, then revalidates before publication.
3. [SnapshotReader.cs](../source/backend/harness/storage/sessions/SnapshotReader.cs),
   [TranscriptHistoryReader.cs](../source/backend/harness/storage/transcript/TranscriptHistoryReader.cs) and
   [MessageContentReader.cs](../source/backend/harness/storage/messages/MessageContentReader.cs) — separate
   bounded reads in short transactions. [DatabaseSchema.cs](../source/backend/harness/storage/DatabaseSchema.cs)
   owns current schema creation and version refusal. Subsequent schema changes add startup
   migrations from the supported baseline onward. Historical migration checkpoints do not
   establish support for schemas below 36.
4. [MessageContentTests.cs](../source/tests/Urd.Backend.Tests/storage/messages/MessageContentTests.cs) and
   [SessionSnapshotStorageTests.cs](../source/tests/Urd.Backend.Tests/storage/sessions/SessionSnapshotStorageTests.cs).

Snapshots are slim committed facts: identity/revision and admission/Stop/settlement state,
latest selection, a short first-user preview, and up to eight pending-input previews. They do not
contain a recent transcript window. The `/history` read returns at most 60 entry descriptors
with text cursors or tool status; `/content` fetches message bytes separately. The browser
navigates the bounded history window and loads visible text on demand.

Call `session.Transcript.ReadContentAsync` with `new MessageContentCursor(messageRef, 0, 0)`.
History and navigation likewise use `session.Transcript`; the former direct session read methods
are removed, with no compatibility aliases. HTTP routes and response shapes are unchanged.
Each page returns at most 16 KiB of original UTF-8 and examines at most 16 immutable segments.
Follow `Next` while `HasMore`; a false value means the current committed tail, not necessarily
final output. Segment-local byte offsets preserve Unicode and embedded NUL; stale revisions
throw `HistoryRevisionConflictException`. `IsClosed` concerns further bytes;
`FinalOutputCommitted` is a saved final marker. Neither means successful execution settlement or
finished cleanup. The browser observes bounded server events, then refreshes snapshot/history
metadata and reads message content on demand.

## Review order

Paths below are relative to the repository. Classes have their own files; small data records and enums
share a file per concept. Read them alongside their owners.

1. [SessionManager.cs](../source/backend/harness/sessions/SessionManager.cs) — canonical handles,
   borrowed dependencies, ID-only discovery and the session-shutdown boundary;
   [SessionIdentity.cs](../source/backend/harness/sessions/SessionIdentity.cs) holds the stored `SessionRecord`
   identity used to create/load handles and the detached `SessionIdPage` discovery page.
2. [SessionBase.cs](../source/backend/harness/sessions/SessionBase.cs) and
   [PrimarySession.cs](../source/backend/harness/sessions/PrimarySession.cs) — admission/driver ownership;
   [UserMessageSubmission.cs](../source/backend/harness/sessions/inputs/UserMessageSubmission.cs) holds the submission, receipt and enums;
   [Stop.cs](../source/backend/harness/sessions/inputs/Stop.cs) holds the public Stop receipt/status;
   [AsyncLock.cs](../source/backend/concurrency/AsyncLock.cs) wraps `SemaphoreSlim` for shared async
   mutual exclusion. Its single-owner lease releases on disposal; it is not a synchronous `Lock`.
3. [SessionExecutionDriver.cs](../source/backend/harness/execution/SessionExecutionDriver.cs) — request
   continuation, background waits, cleanup joins and settlement coordination using the session guard;
   [SessionExecution.cs](../source/backend/harness/execution/SessionExecution.cs) — sequential request/tool
   phases, response streaming, cancellation and cleanup;
   [SessionExecutionRecorder.cs](../source/backend/harness/execution/SessionExecutionRecorder.cs) — guarded
   request/tool progress writes and stale/stopped-execution rejection;
   [LlmResponseAccumulator.cs](../source/backend/harness/execution/LlmResponseAccumulator.cs) — complete
   fake-tool batch validation and bounded JSON freezing;
   [LlmTools.cs](../source/backend/harness/execution/LlmTools.cs) — call/result records; then
   [LlmResponseWriter.cs](../source/backend/harness/execution/LlmResponseWriter.cs) — request-local
   Unicode-safe chunking and flush timing. [LlmRequest.cs](../source/backend/harness/execution/LlmRequest.cs) holds
   `LlmRequest`, `LlmResponseChunk` and `LlmRequestResult`; [SessionExecutionResult.cs](../source/backend/harness/execution/SessionExecutionResult.cs)
   holds the saved whole-execution `SessionExecutionResult` and `ExecutionOutcome`. Their comments identify
   producer/consumer roles and lifecycle guarantees.
4. [UrdStore.cs](../source/backend/harness/storage/UrdStore.cs) — opens the database and exposes
   focused parts: [Database.cs](../source/backend/harness/storage/Database.cs) (connection, lock,
   transactions), [DatabaseSchema.cs](../source/backend/harness/storage/DatabaseSchema.cs) (current schema creation),
   [SessionStorage.cs](../source/backend/harness/storage/sessions/SessionStorage.cs),
   [UserMessageStorage.cs](../source/backend/harness/storage/messages/UserMessageStorage.cs) (receipts),
   [SessionExecutionStorage.cs](../source/backend/harness/storage/execution/SessionExecutionStorage.cs) and
   [LlmResponseStorage.cs](../source/backend/harness/storage/execution/LlmResponseStorage.cs) — atomic execution/request/response and delivery facts;
   these are exposed internally as `UserMessages`, `Executions` and `LlmResponses`.
   [ToolStorage.cs](../source/backend/harness/storage/tools/ToolStorage.cs) — dispatch claims and retained results;
   [LlmContextReader.cs](../source/backend/harness/storage/execution/LlmContextReader.cs) — claimed submissions and
   ordered assistant/tool context, distinct from the public transcript metadata/content projection.
5. [SessionConcurrencyTests.cs](../source/tests/Urd.Backend.Tests/sessions/SessionConcurrencyTests.cs),
   [SessionShutdownTests.cs](../source/tests/Urd.Backend.Tests/sessions/SessionShutdownTests.cs),
   [LlmResponseWriterTests.cs](../source/tests/Urd.Backend.Tests/execution/LlmResponseWriterTests.cs) and
   [SessionExecutionTests.cs](../source/tests/Urd.Backend.Tests/execution/SessionExecutionTests.cs) — whole Core flow,
   concurrent retries, cancelled waiters and lifecycle failures.
6. [ExecutionStorageTests.cs](../source/tests/Urd.Backend.Tests/storage/execution/ExecutionStorageTests.cs) and
   [SessionIdentityTests.cs](../source/tests/Urd.Backend.Tests/sessions/SessionIdentityTests.cs) — storage/registry invariants;
   [TemporaryDatabase.cs](../source/tests/Urd.Backend.Tests/support/TemporaryDatabase.cs) supplies isolated test data.
   `support/` also holds the scripted LLM client, response scripts and execution fixture;
   test folders mirror the source folders.
7. [SteeringFlowTests.cs](../source/tests/Urd.Backend.Tests/sessions/inputs/SteeringFlowTests.cs),
   [ToolExecutionTests.cs](../source/tests/Urd.Backend.Tests/execution/ToolExecutionTests.cs) and
   [ToolStorageTests.cs](../source/tests/Urd.Backend.Tests/storage/tools/ToolStorageTests.cs) — representative
   safe-boundary steering, cleanup before effects, invalid batches and durable claim/result failure.
   See [test scope](testing.md) for current coverage owners and deliberate reductions.
   `support/StoredDeliveries.cs` and `support/StoredTools.cs` supply the corresponding durable evidence.

## Prerequisite and commands

Install the exact SDK declared in `source/global.json` without changing that pin
just to match another machine. SDK **10.0.404** is a stable .NET 10 LTS servicing
release; Microsoft's channel metadata lists active support through 2028-11-14.
It supports this slice's `net10.0` target. No bootstrap/install script is provided.

Run from `source/`, because SDK selection follows the working directory:

```powershell
Set-Location 'C:\dev\repos\urd\source' # or your own copy's source directory
$dotnet = 'C:\Program Files\dotnet\dotnet.exe' # adjust for your SDK installation
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1' # this terminal/child processes only
$env:MSBUILDDISABLENODEREUSE = '1'
& $dotnet --version # must print the global.json pin
& $dotnet restore Urd.slnx --locked-mode --disable-parallel -m:1 -nodeReuse:false
& $dotnet test Urd.slnx --no-restore --configuration Release --disable-build-servers -m:1 -p:UseSharedCompilation=false
```

For iteration, append `--filter 'FullyQualifiedName~ClassName'` to run just the
relevant tests. For a broader pass without launching the browser-tool Chromium
fixtures, use `--filter 'Category!=BrowserToolLoopback'`. Run the real browser-tool
suite with `--filter 'Category=BrowserToolLoopback'` when changing that tool, or
omit the filter to run the full suite. For an isolated run, point `URD_TEST_BROWSER_CACHE`
at an absolute, disposable directory before running `BrowserToolLoopbackTests` or
`WebPageVisitorLiveTests`. A cold cache downloads the pinned Chromium. The latter
also requires `URD_TEST_LIVE_WEB=1`; its rendering fixture serves HTML inside the
browser and checks text produced by JavaScript, without contacting a public site.

Normal restore is locked and must not change the committed `packages.lock.json`
files. A mismatch fails instead of silently upgrading. Restore needs public NuGet
access or already cached packages; it does not require personal credentials.
Test also builds Core, Server and tests with nullable checking and the code-quality gate below.
The command avoids persistent build/compiler servers and limits build parallelism.
If a running development server owns the normal Release files, preserve it and add
`-p:BaseOutputPath=bin/Verification/` to build/test commands. This stages isolated per-project
outputs without changing restore paths. Also add `-p:DefaultItemExcludesInProjectFolder=bin/**`
to exclude every sibling output directory from SDK content globs; otherwise isolated Web SDK
builds can recursively copy previous `bin/` outputs. Browser integration can target that server assembly
with `URD_TEST_SERVER_ASSEMBLY`; never point its temporary test data at a personal profile.

`Microsoft.Data.Sqlite` **10.0.14** follows the stable .NET 10 provider line and
includes its SQLite native bundle. `Microsoft.Extensions.AI.Abstractions` and
`Microsoft.Extensions.AI.OpenAI` **10.11.0** provide the request abstraction and adapter;
OpenAI **2.14.0**, Duende OIDC **7.1.1**, Duende IdentityModel **8.1.0**, and
Microsoft.IdentityModel.JsonWebTokens **8.23.0** are pinned in `Urd.Core.csproj`.
SkiaSharp **4.155.0** supplies bounded tool-image decoding, orientation and conversion.
Tests use xUnit **2.9.3**, runner **4.0.1**, and Microsoft.NET.Test.Sdk **18.11.0**.
SonarAnalyzer.CSharp **10.35.0.4138** is shared through
`source/Directory.Build.props` with `PrivateAssets="all"`; it is a build-time dependency,
not part of the application API/runtime dependency graph. Versions live at these package
references; lockfiles retain the transitive graph and content hashes.

For an intentional reviewed dependency update only, edit the project reference and
regenerate the project locks from `source/` with:

```powershell
& $dotnet restore Urd.slnx --force-evaluate -p:RestoreLockedMode=false --disable-parallel -m:1 -nodeReuse:false
& $dotnet restore Urd.slnx --locked-mode --disable-parallel -m:1 -nodeReuse:false
```

Review the lock changes and run tests before committing. Do not disable locked mode
for ordinary builds. SDK maintenance is a separate explicit `global.json` edit.

## Code-quality gate

Ordinary `dotnet build` and `dotnet test` commands enforce the gate in Core, Server and
their tests, in Debug and Release. No separate lint command, IDE extension, Sonar server
or cloud upload is required. `dotnet test --no-build` deliberately skips compilation
and therefore is not a quality-gate check.

- `source/Directory.Build.props` selects the .NET 10 recommended analyzer rules,
  enables build-time code-style analysis, and loads the pinned Sonar analyzer.
  Compiler/analyzer warnings are errors: a finding stops compilation before tests run.
- `.editorconfig` promotes unused private members, unread private members, dead
  assignments and unused non-public parameters to warnings. Other IDE style rules
  retain their default severities; formatting preferences are not blanket build errors.
- Sonar's enabled-by-default rules catch additional bug and smell patterns. Disabled
  rules and suggestions do not become errors merely because warnings-as-errors is on.
  This is a concrete rule set, not a promise to detect every smell or prove correctness.

Fix findings rather than disabling analysis or lowering severity to make a build pass.
An intentional exception must name the specific rule, explain the actual invariant or
false positive, and cover the smallest practical scope. There is no blanket existing-code
baseline. Current local exceptions preserve private execution signals, deferred validation
of captured input arguments, the async lock's managed-only semaphore use, and deliberately
failing provider cleanup in a test. CA1861 alone is disabled for test sources so expected
arrays stay beside their assertions rather than becoming shared fixture fields; production
keeps that rule. Revisit exceptions when their surrounding behavior changes.

Analyzer upgrades are reviewed dependency changes: update the shared reference and project
locks, triage new diagnostics, then run tests. Verify the gate itself with deliberately bad
code in an isolated copy: builds and tests must exit unsuccessfully with the expected rule
IDs, and clean code must pass again after removing the probe. Passing tests or analyzers
still does not replace review of ownership, concurrency, SQL or error handling.

## Test effectiveness

Prefer improving an existing behavioral case over adding overlapping tests or fixture
machinery. Assert observable outcomes and durable state, not private helper calls or
incidental execution order. Assertions on durable state read through the shared `support/`
readers (`StoredExecutions`, `StoredSubmissions`, `StoredLlmResponses`, `StoredSessions`, `StoredDeliveries`, `StoredTools`),
not ad-hoc SQL, so schema evolution
touches one reader instead of every test. Raw `Scalar(...)` observation inside a `*Tests.cs`
file needs a same-line `// raw-sql:` justification, which the pre-commit hook enforces on
staged files; current-schema constraint checks and fixture-owned witness tables are the expected
exceptions. Forging state the API would never produce (stale revisions, corrupt bytes,
rollback witnesses) stays in arrangement code, shared where repeated (for example
`TemporaryDatabase.ForceHistoryRevision`). Coverage helps find untested paths; it is not a quality score
or a percentage target. For critical invariants, use small semantic mutations in an
isolated copy and verify that tests—not compiler/analyzer errors—reject the broken
behavior. Keep waits bounded and cleanup safe; teardown must not mask the original
assertion failure or dispose resources while owned work may still be running.

## Local secret checks

From the repository root, enable the staged-change commit check on each new Windows x64
checkout:

```powershell
powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File .githooks/install.ps1
```

The installer downloads pinned Gitleaks **8.30.1**, verifies its SHA256, stores the binary
and license under ignored `.tools/gitleaks/`, and sets only this checkout's
`core.hooksPath` to `.githooks`. It refuses to replace another hook setup. No machine-wide
installation or CI is involved. Other platforms need their native Gitleaks binary at
`.tools/gitleaks/gitleaks` and the same local hook setting; the installer is Windows x64 only.

Commits scan **staged changes**, not the working copy or full history, using the standard
rules in `.gitleaks.toml`. Findings are redacted; findings, scanner errors and a missing
scanner block the commit. Commits do not download tools or run builds/tests. The hook also rejects staged `*Tests.cs`
changes whose raw SQL observation lacks a `// raw-sql:` justification (see Test
effectiveness). Re-run the
installer if the managed scanner is missing; review the version and checksum together
when upgrading it. Investigate findings rather than bypassing the check or adding a
blanket allowlist. Hooks are a local guardrail, not access control or proof that no secret
exists. Existing history needs a separate scan.

Local `.env` files and SQLite databases/sidecars are ignored; `.env.example` and
`.env.template` remain trackable and must contain placeholders, never real credentials.
Git attributes normalize text to LF, preserve detected binary files, and check out
`.bat`/`.cmd` files with CRLF. Adding this policy does not require mass-renormalizing files.

## Outputs and data

Normal generated `bin/`, `obj/` and test results stay inside the repository and are
ignored. NuGet uses its standard package cache. The instruction-resource catalog is a
rebuildable sidecar at `<DataRoot>/urd.sqlite.instructions.sqlite` (plus SQLite sidecars),
separate from the durable `<DataRoot>/urd.sqlite` session database. Tests own disposable
temporary SQLite directories; they must not open personal sessions, credentials or the per-user
OS profile. Build/test never resets application data. See the [portable Windows trial](first-windows-release-plan.md#run-the-portable-trial)
for packaging and staged-build activation. When agents share a checkout, assign one owner
for restore/build/test and run commands that write the same outputs serially. Agree on file
ownership before editing; if unexpected edits overlap your work, check with the other writer
or the owner before replacing them.
