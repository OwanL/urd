# Urd architecture audit

This is the decision record, not a list of confirmed defects or approval to rewrite Urd. See the [implementation plan](implementation-plan.md) for sequencing and review gates and the [diagnostics plan](error-handling-plan.md) for cross-cutting checks.

## Agreed direction

Follow a request through the [session and shared turn](../architecture/sessions.md#session-loop),
[context preparation](../architecture/context.md#sessioncontextmanager), [provider architecture](../architecture/provider-resilience.md#provider-architecture),
[execution owners](../architecture/execution.md#session-execution), [tool dispatch](../architecture/execution.md#tool-dispatch)
and [storage-owned transactions](../architecture/overview.md#storage-owned-transactions). Those guides own the decisions.
The source map below describes existing code; the checks here guide migration, not a second design.

### Naming conventions

Use the same words for the same operation in sessions, execution and storage. Prefer names
that describe the work: `SubmitUserMessage`, `QueuePrompt`, `CollectPending`, `CreateNextRequest`
and `Append`. Avoid `Claim`, `Admit`, `Admission` and `ClaimedRequest` in new APIs. Existing
names in the source map describe today's code.

- `Create` makes a new record, `Read` retrieves it, `Save` persists supplied data, `Update`
  changes an existing record and `Delete` removes it.
- `Start` records the beginning of work; `Complete` records its outcome. Creating a request
  does not mean it has been sent.
- Use `Try` when refusal is an expected result, as in `TryStart`. Keep storage failures
  distinct from refusals.

Name the storage class and `UrdStore` property explicitly, then keep the verb short.
Use `store.SessionInputs.SubmitUserMessage`, not `store.Inputs.SubmitSessionInput`.

| Storage class | Planned access |
| --- | --- |
| `SessionStorage` | `store.Sessions` |
| `SessionInputStorage` | `store.SessionInputs` |
| `SessionExecutionStorage` | `store.SessionExecutions` |
| `LlmResponseStorage` | `store.LlmResponses` |
| `ToolStorage` | `store.Tools` |
| `ProviderStorage` | `store.Providers` |
| `PreferencesStorage` | `store.Preferences` |

## How we will judge the design

Start with the [system boundaries](../architecture/overview.md) and existing [code review criteria](testing.md#code-shape-and-review). Use [chess-swing](https://github.com/OwanL/chess-swing) to calibrate what the code should feel like to read. There, `PieceType` tells you how a piece moves without making you read each rule. `BoardHeuristic` applies a shared calculation without the individual factors knowing about one another.

For each area, try both reading a familiar operation and adding a plausible variation on paper:

- Can a reader find the entry point and understand the operation from the names and order of the calls? Show actual usage, not just a directory tree.
- Where does a rule live? Who can change the state it protects? Who starts, stops and settles work, including when the result is uncertain?
- What behaviour does a new implementation get automatically? Which existing classes must know its concrete type? Look for special cases scattered across callers, parallel flags and policies inferred from text.
- Are apparent duplicates actually the same rule? Would sharing them clarify the flow or hide a distinction? Look for unnecessary indirection as well as missing abstractions.
- Which parts should stay as they are? Keep simple local logic and deliberate exceptions when they have a clear owner. File size, age and author are not findings.

## First map: who owns a Send?

Source reading at `24306e0f`, not a runtime test or a verdict on the whole system. This traces the composer in an established chat. First Send in a new chat uses a different admission path. Restart is not covered. The unit of work matters: one session can host many executions, one execution can make several model requests, and one request can have multiple provider attempts. A tool call is not a provider attempt.

```mermaid
flowchart TD
  UI[Browser or VS Code sidebar] -->|Send| HTTP[SessionRoutes.QueuePromptAsync]
  HTTP -->|enqueue| Input["PrimarySession → SessionInputs"]
  Input -->|queue and receipt| DB[(UrdStore / SQLite)]
  Input -->|when eligible| Dispatch[SessionInputs.DispatchPromptsAsync]
  Dispatch -->|admission| DB
  Dispatch -->|start or wake| Run[SessionExecutionDriver]
  Run -->|one request| Request[SessionExecution]
  Request -->|stream| Stream[LlmResponseRunner]
  Stream -->|via ProviderChatClient| Provider["ProviderRequests → transport"]
  Request -->|save request outcome| Recorder[SessionExecutionRecorder]
  Request -->|only after accepted completion| Tools["SessionToolExecution → ToolInvoker"]
  Tools -->|claim and save results| Recorder
  Recorder --> DB
  Recorder -->|publish change| Updates[Server events and transcript sync]
  Updates -->|observe| UI
```

**Host lifetime.** `Start.sh` or the Windows launcher starts the server; under build management `BuildHost` supervises the selected server child. The server owns the profile lock and opens `UrdStore`. Server `Program` connects `PreferenceManager`, `ProviderManager`, `McpConnections`, `SessionManager` and HTTP/event delivery. The VS Code sidebar attaches to the backend. Disconnecting a view does not stop an execution. Core has no project dependency on the host.

**Before execution.** [Chat.postPrompt](../../source/ui/chat/Chat.tsx#L531) → `WorkspaceCommands.enqueuePrompt` → [PromptQueueCommands](../../source/ui/workspace/PromptQueueCommands.ts) → `SessionClient.enqueuePrompt` → [SessionRoutes.QueuePromptAsync](../../source/hosting/server/SessionRoutes.cs#L182). A queued receipt means the prompt was saved, not that it has been sent to a model. On a lost acknowledgement the client retains the original submission, can check its receipt and can retry that same submission without requeueing it. [NewChatDraft](../../source/ui/workspace/NewChatDraft.ts#L456) instead uses `submitMessage` for first Send after preparation. Do not collapse these different promises into one success flag.

**Inside Core.** Paths below are under `source/backend/harness/`.

| Lifetime | Where to read | Decision or guarantee |
| --- | --- | --- |
| Session and input | [SessionInputs.QueuePromptAsync](../../source/backend/harness/sessions/inputs/SessionInputs.cs#L52) and [DispatchPromptsAsync](../../source/backend/harness/sessions/inputs/SessionInputs.cs#L123) | `PromptQueueStorage.Enqueue` saves the queue decision. Dispatch uses `PromptQueueStorage.Admit` and `UserMessageStorage.TryAdmitQueued` to attach input to a run. A newly admitted input may start, restore or wake work. Registration happens under the session lock; new work starts after unlock. |
| Current run | [SessionExecutionController.Register](../../source/backend/harness/sessions/SessionExecutionController.cs#L24) | Creates the execution identity (session, execution, history revision), recorder, work and driver. The controller manages current ownership and stopping the tree. |
| Run loop | [SessionExecutionDriver.RunAsync](../../source/backend/harness/execution/SessionExecutionDriver.cs#L84) and `AdvanceAsync` | Claim a request, run it, then claim more, wait for background work or finish. Join owned tasks and Stop callbacks outside the session lock. |
| Model request | [SessionExecution.RunRequestAsync](../../source/backend/harness/execution/SessionExecution.cs#L132) | Prepares input, handles context overflow, records the outcome and only then dispatches an accepted response's tools. The same class also coordinates titles, compaction and one tool-free replacement for oversized output. |
| Stream and transport | [LlmResponseRunner](../../source/backend/harness/execution/LlmResponseRunner.cs) and [ProviderRequests](../../source/backend/harness/providers/ProviderRequests.cs#L51) | The runner consumes and closes a stream; the provider handles connection health, attempts and transport fallback. A stream can retract provisional output before yielding a replacement. |
| Tool call | [SessionToolExecution.RunBatchAsync](../../source/backend/harness/execution/SessionToolExecution.cs#L64) and [ToolInvoker](../../source/backend/harness/execution/ToolInvoker.cs) | Claim before invocation. Foreground calls join the batch; background calls remain owned. Auxiliary conversations reuse the invoker and response runner without owning a separate session. |
| Execution writes | [SessionExecutionRecorder.RecordChangeAsync](../../source/backend/harness/execution/SessionExecutionRecorder.cs#L271) | Check authority under the lock, save, then publish the change. A stale execution may not update its replacement. This is durable application state, not the diagnostic log. |

**Back to the reader.** [RecordOutputAsync](../../source/backend/harness/execution/SessionExecutionRecorder.cs#L114) appends a segment before `PublishChange`. [TranscriptSyncPublisher](../../source/hosting/server/transcript-sync/TranscriptSyncPublisher.cs#L111) schedules projection separately from the writer. `TranscriptProjectionReader` reads a bounded window; snapshot or delta frames reach the client via server-sent events. [TranscriptSync](../../source/ui/sessions/transcript/TranscriptSync.ts#L549) stages them for the viewport. Keep the separation: a slow view must not hold up execution writes.

**Logging gap.** `DispatchPromptsAsync` passes the raw exception to `Trace.TraceError` rather than a structured diagnostic. Audit the configured listeners before drawing conclusions about what reaches disk. A failure here is different from a rejected enqueue or a later provider failure.

## Migration and verification

### Session core — decided

Keep the [existing session hierarchy](../architecture/sessions.md#session-core). The registry, shutdown and transcript sync need a common type for primary and subagent sessions. Title and pruning need the same turn safeguards, not that lifetime. Share `SessionLoop` by composition. The map above describes the current code, not the [target execution owners](../architecture/execution.md#session-execution).

**Implementation order and checks:**

1. **Move session-specific choices first.** Move [title input selection](../../source/backend/harness/execution/SessionExecution.cs#L373) to the primary and subagent types. Check the first user prompt versus the child's assignment, not its inherited quote. Keep public commands stable; remove unnecessary forwarding through `SessionBase`.
2. **Separate waking from reporting a tool outcome.** Today [title completion](../../source/backend/harness/execution/SessionExecution.cs#L418) goes through [ReportToolOutcome](../../source/backend/harness/execution/SessionExecutionDriver.cs#L54). Hold a title open during main output and steering. Completing it alone must not send another request. Race it with a late tool result and deliver that result once. Stop must join cleanup. Generation failure permits fallback; a failed title save must retain its cause and stop work promptly.
3. **Prove the shared loop with primary and title.** Both already use `LlmResponseRunner` and `ToolInvoker`. Reject a response save in each path and verify that no tool runs. Keep one correction for an invalid title, isolated histories, tool offers and usage attribution. Return the turn outcome to the execution owner; do not move waits, settlement or recovery into the loop. Keep one-shot summaries outside the loop.
4. **Consolidate execution ownership.** The [driver](../../source/backend/harness/execution/SessionExecutionDriver.cs#L16) forwards activity and cancellation state to `SessionExecution`, yet both handle Stop. Move turn ordering, title policy and compaction coordination out first. Consolidate the lifetime responsibilities, migrate callers and then remove the driver. Test a child's final report, pending callbacks, a saved pause without a live owner, restart on either side of the send marker and a stale callback after resuming the same execution ID. Narrow the recorder and scheduler separately before renaming them.
5. **Extend to pruning.** Preserve [prepass timing and inheritance](../architecture/context.md#pruning), ordinary context reuse, parallel category selection, instruction-only overflow retries and distinct `PruningCategory<T>` fallbacks. Compare first Send, follow-up and prepass costs against the original paths, including provider calls and storage transactions.

Use the existing local suites as starting points: `StartingPrepassTests`, `SubagentRunTests`, `AuxiliaryRecordingTests`, `BackgroundToolExecutionTests`, `SessionStopTests`, `SessionShutdownTests`, `PausedExecutionRecoveryTests` and `AutomaticCompactionTests`. Check behaviour rather than the names of the internal owners.

### Session input storage — decided

1. Move transaction composition from [SessionInputs](../../source/backend/harness/sessions/inputs/SessionInputs.cs) into `SessionInputStorage.SubmitUserMessage`. Reuse the existing pause and transaction logic. Keep live execution decisions in the session. Verify a failed write rolls back all related records and a lost acknowledgement returns the saved receipt on retry.
2. Apply the same boundary to `QueuePrompt`, `DispatchPrompts` and `Continue`. Check that a queued prompt survives restart, a repeated Continue cannot resume a later pause, and shutdown cannot race a new start. Inject a publication failure after commit: the receipt must survive without a provider call.
3. For the session's `CreateNextRequest` path, adapt the existing [storage operation](../../source/backend/harness/storage/execution/SessionExecutionStorage.cs#L21) to the planned name `store.SessionExecutions.CreateRequest`. It already assigns inputs and captures history together. Keep preparation outside both locks; do not add another path. Check a late tool result against the next request and restart.

### Storage review — decisions and follow-up

- **Keep** SQLite, its concurrency model and migrations. Preserve stored enum values and JSON formats when refactoring.
- **Temporary tool output:** keep disposable files in OS temporary storage. Leave cleanup to the host without assuming a retention period or guaranteed deletion. Create files with owner-only access. Check Bash, web reads, browser snapshots and the shared output limit under permissive defaults.
- **Keep build switching as is for now.** On a disposable profile, closing a chat between checkpoint and rollback deleted its unique user, tool and Markdown images. After [restore](../../source/hosting/server/build-management/BuildHostRestore.cs) and restart the database references returned, but not the files. Keep preserved shared images until the last referencing chat closed. Avoid closing chats during an unconfirmed trial. Revisit this limitation when planning distribution and automatic updates: deferring deletion would require compatible candidates, while a supervisor snapshot would touch every image on each switch.

### Send acknowledgement — decided

Keep pending requests local to the browser tab. Reload checks the saved submission ID; only explicit Retry resends the original request. Other clients can read the conversation without inheriting the pending request.

For direct Send and queued prompts, reserve HTTP 400 for known invalid requests rejected before commit. Narrow the [route exception filter](../../source/hosting/server/RouteExceptionFilter.cs) mapping: an `ArgumentException` or `JsonException` from inside Core is not by itself proof of bad input. Keep unexpected failures as server errors so the client can check the receipt.

Test both paths: a malformed first attempt leaves the draft editable and stores no submission. Inject a failure after commit, reload and verify the matching receipt resolves the uncertainty without another submission. A missing receipt is not a refusal.

### Browser transcript — decided

Apply the [browser responsibilities](../architecture/transcript.md#browser-responsibilities) in separate steps. Keep the wire protocol and rendering behaviour unchanged.

1. Use named options in `TranscriptSync.select` and `open`. Check held tab switches, explicit seeks and reconnects with `TranscriptSync.test.ts`.
2. Consolidate history sizing in `TranscriptCoverage`. Check both directions at the selection limit, a change of direction during a pending read and a window that does not fill the viewport. Verify that dragging a selection into older history preserves the text and reading anchor.
3. Assess the `useTranscriptStaging` interface before extracting it. Check that a superseded candidate cannot replace the live view. Reuse the viewport and streaming image browser cases for resize, focus, image reuse and fallback when the live rows do not fill the viewport.

### UI reliability and performance — planned

Keep the [workspace owners](ui.md#workspace-composition) and shared controls. Make three local changes:

1. **Isolate damaged drafts.** If the workspace is valid, [WorkspacePersistence](../../source/ui/workspace/WorkspacePersistence.ts) should discard only the malformed draft record. Show that the affected chat reverted to its last saved snapshot. Corrupt one of two drafts and verify the other draft, selection and pending submission journal survive reload. Keep whole-workspace discard for invalid workspace shapes and explicit Retry for storage access failures.
2. **Batch title saves.** In a cold Chromium fixture with 128 chats, [incoming titles](../../source/ui/workspace/useSessionEvents.ts) contributed to 129 full workspace writes and 16,512 draft reads. Display titles immediately but persist a burst together. Count writes and reads again. Verify typing still writes one draft and a command during the batch still saves the latest workspace synchronously before dispatch.
3. **Handle lost MCP acknowledgements.** If Connect or Reconnect may have started, [McpSettingsController](../../source/ui/mcp/McpSettingsController.ts) should report an unknown outcome and refresh the server list. Absence from the list does not prove failure. Simulate acceptance followed by a lost response: verify one POST, a list read and no automatic retry. Keep specific errors for confirmed rejections.

### Preference updates across clients — keep as is

Keep the existing refresh behaviour and collection writes. Two clients editing the same list can overwrite each other's changes, but there's no reported problem to justify new server events or per-item commands. Revisit if concurrent edits cause lost changes in practice.

### Profile secrets and integrations — decided

Keep the [profile key and recovery rules](../features/profile-secrets.md). An unreadable key is not a request to replace it or sign in again. Keep the existing provider, browser and MCP integration boundaries.

[ProfileSecrets](../../source/hosting/server/security/ProfileSecrets.cs) reports storage as unavailable after five seconds, but the original vault call can still succeed. An open provider setup or Settings view can then keep showing the warning until Retry or refocus. Expose whether that attempt is still pending in the local status response rather than matching the warning text.

While the view is visible and that attempt is pending, let [useProfileSecrets](../../source/ui/profile-secrets/useProfileSecrets.ts) recheck status for a bounded period. Use reads only, not automatic Retry. Stop on completion or expiry; do not extend the deadline on every read. Preserve manual Retry, focus refresh and the separate systemd repair watch. Do not add general cross-client polling.

Test a late unlock without a focus change: refresh provider choices once, with no second vault call. Also check a completed failure, a permanently pending call, hiding the view and closing it.

### Launchers, CLI and packaging — decided direction

Urd is a server. The browser and VS Code are clients. Keep [simple startup and profile ownership](../releases/guide.md#profiles-and-activation). The following CLI behaviour is **planned**, not available today.

| User action | Target and result |
| --- | --- |
| Install, or first normal portable launch | Make `urd` available on the user's PATH by default. Automatically add a reversible entry if needed, including on Unix. Do this once, not on every server start. The command installation is independent of the selected build. |
| Status, open, logs, settings and lifecycle | Use the running instance for the selected profile, not the copy that installed the command or the current directory. If stopped, status and open report that; neither silently starts a server. Include diagnostics and build management, not just read-only commands. |
| Test or build | Use the current checkout or an explicit source path. Ask for a path if no checkout can be identified. Producing a build does not activate it. |
| Start | Resume the last confirmed build for that profile: a successful normal launch or an explicitly kept trial. Never choose the newest output just because it exists. If the recorded build is missing, require an explicit choice. Let the service manager control managed services. |
| Stop or restart | Immediately interrupt all sessions without a prompt or waiting for their work to finish. Drain cleanup safely. Roll back an unconfirmed trial. Stop leaves the profile stopped; restart returns to the confirmed build. Do not report completion from the departing server's acknowledgement. |

**Compatibility constraints.** Preserve [Windows copy selection](../../source/hosting/launcher/Program.cs), PortableGit, tray handoff and the [sidebar](../../source/vscode/launcher.js) invoking the selected `Start.exe --no-open` with only the loopback origin on stdout. Keep [Start.sh](../../Start.sh) in the foreground with terminal signals and the current [readiness record](server.md#run). Neither client selection nor `--no-open` determines installation intent. Keep CLI output separate.

**Design to verify, not settled policy.** Use positive package intent plus launcher context, not a directory name, `.git` or `build-manifest.json`: [Unix build and package](../../scripts/portable-unix.sh) both write the manifest. A package-only marker inside `app/` avoids the [three-entry Windows stage](../../scripts/windows-stage.ps1); it is not proof of identity. Exclude tests, stages, trials and isolated launches from automatic registration. Never overwrite an unrelated command. Resolve opt-out, multiple copies, source installs and unsupported shells before shipping.

**Lifecycle gap.** [BuildHost](../../source/hosting/server/build-management/BuildHost.cs#L150-L187) can roll back and launch another child after trial exit, or defer rollback until next startup when the host stops. [Server shutdown](../../source/hosting/server/Program.cs#L234-L265) can lose its discovery pipe before releasing the profile lock. Neither event proves the requested final state. The [image rollback limitation](#storage-review--decisions-and-follow-up) remains deferred; a successful database rollback is not a full file restore.

### Tool migration

Test the [dispatch design](../architecture/execution.md#tool-dispatch) independently of the loop extraction. Use local, owned profiles. Start with `read` and its family variants before migrating other built-ins.

1. **Separate definitions from calls.** Run two reads concurrently with different paths and cancellation tokens. Verify distinct instances and progress, shared resource ownership and unchanged queue order. Check `wake: false`, omitted `wake` and explicit null in `AskAgentSchedulingTests`; reject unavailable, unoffered and revoked calls without effects. Confirm title and pruning cannot invoke session operations. Page a `web_read` across calls without refetching or sharing cursors between sessions.
2. **Compare declarations before switching generators.** [Matching](../../source/backend/harness/providers/openai/AgentToolDeclaration.cs#L10-L13) compares descriptions and raw schema text. Reopen old snapshots in `StartingContextSessionTests` and cover [existing compatibility failures](harness-audit.md#1-upgrading-a-built-in-tools-schema-or-description-breaks-that-tool-in-existing-sessions-until-compaction): required-to-optional `includeUserInput`, the `list_agents` wording change, legacy Bash timeout and family switches. Verify known safe mappings, rejection of incompatible definitions and unchanged history. Do not relax live authorisation to pass this test.
3. **Exercise the boundaries.** Race Stop before invocation, during staging, after publication and during pruning. Check actual file contents and recorded outcomes. Cancel a queued mutation between two others; a later read must still wait. Check [alias wording](error-handling-plan.md#file-tool-aliases), held cleanup, failed result saves and resumed subagents without duplicate effects. Compare allocations and latency for a normal call and a full batch.

**Question delivery:** reproduce [issue 13](harness-audit.md#13-answer_agent-is-offered-unconditionally-and-cancelled-questions-keep-stale-answer-cues) with both protected and pruned catalogues. Check `answer_agent` against the question presented to that request, including cancellation and compaction. Keep the execution-time rejection of late answers even if the offer is narrowed.

### Send marker — verify before moving request ownership

**Reproduced at `ae7d9efc`.** With delegation enabled, hold the client factory or the delegation eligibility check in [request preparation](../../source/backend/harness/execution/SessionExecution.cs), Stop, reopen the store and end the paused run. Neither case called the scripted main chat client. In the first case the input was pending on reopen and then reported as not sent. In the second, the attempt was already committed: input remained in history and was not offered as unsent. This demonstrates a difference in placement, not lost history or proof of delivery.

**Approved separately from C3:** finish the eligibility check before the [guarded commit](../architecture/execution.md#send-attempt-and-result-recording) so both interruptions leave input pending. Verify question presentation, context activation and a failed commit with no provider call. Once the attempt commits, keep the input in history even if contact is uncertain. Do not replay it.

### Conversation history query — planned, not implemented

In [LlmContextReader.ReadRows](../../source/backend/harness/storage/execution/LlmContextReader.cs#L39), use `WITH requests AS MATERIALIZED` so SQLite selects eligible requests once and reuses them across the query. Keep history capture inside the request claim transaction and message preparation outside it. This optimisation does not depend on splitting the reader into separate classes.

On synthetic histories using Urd’s .NET SQLite runtime (3.53.3), median CPU time for the query and row iteration fell from 1.16 to 0.84 ms at 16 requests and from 3.53 to 2.67 ms at 256 requests. Ordered rows matched. These are not end-to-end timings. Before shipping, recheck ordered results with provider responses, tool completions, continuation omissions and compaction boundaries. Measure the full claim separately to check the effect on time holding the writer lock.

### Tool result pruning — proposed for review

[Harness issue 7](harness-audit.md#7-large-inline-tool-outputs-up-to-50-kib-bypass-pruning-and-stay-in-model-history) found that Bash produced 124 of 147 large results. [ToolInvoker](../../source/backend/harness/execution/ToolInvoker.cs) limits output before pruning; [ToolResultPruner](../../source/backend/harness/tools/pruning/ToolResultPruner.cs) skips spills and errors. A failed search can therefore leave 50 KiB of repeated diagnostics in every subsequent request until compaction.

Keep the [result interface](../architecture/execution.md#running-a-call) and one saved result for delivery and replay. Revisit **when we discard text**, not [starting resource selection](../architecture/context.md#pruning). Fix ordering and eligibility before adding new summaries.

1. **Preserve the original, prune, then truncate the preview.** [BashOutput](../../source/backend/harness/tools/shell/BashOutput.cs) already drops the beginning of long output before the shared limit runs. Swapping two calls in `ToolInvoker` is not enough. Keep memory bounded and spill the original bytes as today. Let existing grouping rules see complete records as they arrive or through a bounded pass over the spill. In a synthetic search, grouping first kept all 1,200 matches in 25 KiB; today's 50 KiB tail kept 572.
2. **Cut off large previews much earlier.** Compare 8 and 16 KiB Bash previews after pruning against today's 50 KiB ceiling. Include the omission notice, temporary file path when available and command status in the budget. Do not lower the shared limit for other tools. Pick the threshold by task accuracy and total cost including follow-up reads.
3. **Handle noisy failures without hiding the failure.** A spill or nonzero exit alone should not prevent safe grouping. Preserve distinct diagnostics, affected paths, exit status, timeouts and uncertainty about cleanup. Follow the [diagnostics plan](error-handling-plan.md#which-events-matter): ordinary command failures and truncation stay in the session. Log unexpected pruning, spill or recording faults with safe metadata only, never command text or output. Do not rerun the command or mask its outcome.

**First cases:** a read-only recount at the original cutoff found 711 of the 1,455 live Bash calls still retained. Grouped by first command after setup, `grep`/`rg`/`git grep` led 118 calls (14 results ≥16 KiB), `sed`/`cat`/`nl` led 93 (11 large) and `find` led 91 (8 large). These are fixture priorities, not attribution: 41 of 43 large calls appeared to combine commands. Include pipelines and mixed output; do not infer the format from the first command alone.

**Compare before deciding:** on synthetic examples both below and above the existing limits, compare today's output, plain excerpts and command-specific summaries. [OpenAI’s Codex guide](https://developers.openai.com/cookbook/examples/gpt-5/codex_prompting_guide#tool-response-truncation) recommends keeping the beginning and end with a marked gap. [Claude Code](https://code.claude.com/docs/en/tools-reference#output-limits) distinguishes a file-backed preview from a failure excerpt. Test grouping every match by path against showing only counts and examples. Use numbered source excerpts to catch changes to text or line numbers.

Can the agent still find a lone match among permission failures, identify every affected path and recover omitted details if a temporary file disappears? Check direct, background and auxiliary delivery, recovery and [Raw inspection](../features/transcript.md). Measure follow-up calls, total input and task accuracy, not just preview size.

## Provider request ownership

**Decided:** [provider architecture](../architecture/provider-resilience.md#provider-architecture).
Keep the [current provider contracts](../features/providers.md) as acceptance criteria. Migrate in this order:

1. **Test existing safeguards first.** In `ProviderManagerTests`, cover concurrent refreshes, a caller leaving a shared refresh, credentials changing mid-request and late results after removal. Verify independent connections still work in parallel.
2. **Extract configured providers.** Move route-specific decisions out of [ProviderManager](../../source/backend/harness/providers/ProviderManager.cs) without duplicating its locks, caches or request engine. Exercise Copilot protocol changes, two Ollama endpoints and a catalogue refresh during a running selection.
3. **Compare both inference entry points.** Run the same scripted streams through `LlmModel` and `IChatClient`. Check partial output with and without retraction, native drafts, terminal rejection, manual pause/resume and cancellation cleanup. Count usage per attempt, not per logical request. Check existing public `UsageContext` callers before changing compatibility.
4. **Remove transport details from sessions.** Replace [session-owned socket options](../../source/backend/harness/execution/SessionExecution.cs#L478-L487) and [Anthropic's OpenAI-key check](../../source/backend/harness/providers/anthropic/AnthropicRequest.cs#L28) with explicit conversation participation. Verify unchanged wire behaviour, no diagnostic metadata and no invented request IDs for summaries or standalone tests. Extend `ChatGptSocketRunTests` to check reuse, invalidation and fallback across sends but never across sessions, connection generations or concurrent auxiliary work.

**Open implementation question: who discards an unsuccessful reply?** A transport retry uses `LlmResponseRunner` and `LlmResponseAccumulator.RetractAsync` while the stream is live. Oversized output takes a different path in `SessionExecution.SendLlmRequestAsync` after the runner returns. Both already call `SessionExecutionRecorder.RetractResponseAsync`; both also handle activity and output estimates. Compare what must be reset together with what is unique to a live stream. Do not merge different retry policies just because cleanup overlaps. Existing checks: `InterruptedAttemptRetractsBeforeRetryAndNeverDispatchesItsTools` and `OversizedResponseDuringBackgroundWorkGetsOneReplacement`.

## Review passes

Use the [diagnostic requirements and examples](error-handling-plan.md) when reviewing each area. Identify which classes can supply the facts, where common behaviour belongs and where it would be duplicated. Do not impose a logging framework before the scan.

Record the revision being reviewed. Distinguish committed source, concurrent edits and the running build. Start with a short map of dependencies and state owners; follow real operations across projects rather than assigning each folder a score. Use history selectively to understand why exceptions exist. Do not change the code during discovery.

| Area | Trace or change exercise | What to establish |
| --- | --- | --- |
| Sessions, execution and providers | Follow a streamed response rejected with pending work through replacement, cancellation or failure. Compare transport retry and session recovery. | Who owns a request, an attempt, the provisional response and each pending call? What prevents duplicated effects? |
| Tools, subagents, MCP and resource lifetimes | Add a hypothetical file-saving tool. Race Stop with a successful save; contrast a malformed call, failed cleanup and a child agent finishing. | Why does `ToolInvoker` recognise individual file tools? Can a new tool inherit the right guarantees without teaching every caller its type? |
| Context, compaction and auxiliary work | Trace starting context, tool visibility, title generation and compaction across a resumed session. | Which decisions genuinely need the session coordinator? Which operations have their own state and lifetime? |
| Storage, concurrency and usage | Follow admission, commit, publication and restart for a request with a late result. Trace usage accounting across retries. | Identify the authoritative writer, transaction and ordering rules. Which state can be rebuilt or must survive restart? |
| Server, clients and session commands | Lose the acknowledgement after Send commits. Reconnect or reload from another client. | Trace operation identity from browser to durable receipt. Confirm no duplicate submission and no false claim of success or refusal. |
| Transcript and workspace | Inspect a long streaming session in two clients while one reader scrolls and opens a detail. | Trace projection, HTTP/SSE, client state and rendering. Check bounded reads, retained data, focus and reading position. Measure if performance drives a recommendation. |
| Preferences, profile secrets and integrations | Follow an edited provider setting from UI to storage and active clients; contrast a browser-local draft. | Locate validation, ownership, propagation and privacy boundaries. Check how a new setting would inherit them. |
| Launcher, build management, VS Code and release scripts | Trace start, attach, failed trial and shutdown. | Who owns the process, selected build, data root and diagnostics? Check what is shared and what genuinely differs across hosts. |

## Owner decisions and delivery

1. Bring the owner a short map and the highest-value design questions first. For each finding show a concrete change that is awkward or unsafe today, the current call path with file references, the invariant to protect and evidence for the concern. Separate demonstrated defects from maintainability risks.
2. Review one related set of decisions at a time. Show current and proposed class responsibilities and a small before/after usage example. Compare keeping the current design, a local fix and a structural change where credible. State what disappears, the costs and what could regress. **Get the owner's design decision before structural implementation.**
3. Record accepted, declined and deferred changes with rationale and dependencies. Reconcile decisions with the owning architecture guides. Avoid growing a parallel specification here.
4. For accepted work, sequence small reviewable changes around behavioural checks. Preserve existing contracts unless changing them is explicitly agreed. Use local tests, owned profiles and the existing test budget. Keep mechanical moves separate from policy changes. Review the first implementation against the approved shape before repeating it elsewhere.

The review is complete when each area has an evidenced keep/change/defer decision, unresolved questions have owners, and agreed changes have a verification path. The number of classes removed or added is not a success measure.
