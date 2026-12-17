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

Source reading begun at `24306e0f`, updated through execution consolidation. This is not a runtime test or a verdict on the whole system. This traces the composer in an established chat. First Send in a new chat uses a different admission path. Restart is not covered. The unit of work matters: one session can host many executions, one execution can make several model requests, and one request can have multiple provider attempts. A tool call is not a provider attempt.

```mermaid
flowchart TD
  UI[Browser or VS Code sidebar] -->|Send| HTTP[SessionRoutes.QueuePromptAsync]
  HTTP -->|enqueue| Input["PrimarySession → SessionInputs"]
  Input -->|queue and receipt| DB[(UrdStore / SQLite)]
  Input -->|when eligible| Dispatch[SessionInputs.DispatchPromptsAsync]
  Dispatch -->|admission| DB
  Dispatch -->|start or wake| Request[SessionExecution]
  Request --> Turn[SessionLoop]
  Turn -->|stream| Stream[LlmResponseRunner]
  Stream -->|via ProviderChatClient| Provider["ProviderRequests → transport"]
  Turn -->|save request outcome| Recorder[SessionExecutionRecorder]
  Turn -->|only after accepted completion| Tools["SessionToolExecution → ToolInvoker"]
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
| Session and input | [SessionInputs.QueuePromptAsync](../../source/backend/harness/sessions/inputs/SessionInputs.cs#L51) and [DispatchPromptsAsync](../../source/backend/harness/sessions/inputs/SessionInputs.cs#L143) | `PromptQueueStorage.Enqueue` saves the queue decision. Scheduled dispatch uses `SessionInputStorage.DispatchPrompts`; steering calls `PromptQueueStorage.Admit` directly. A newly admitted input may start, restore or wake work. Registration happens under the session lock; new work starts after unlock. |
| Current run | [SessionExecutionController.Register](../../source/backend/harness/sessions/SessionExecutionController.cs#L23) | Registers a `SessionExecution` with its identity (session, execution, history revision) and retains its task. The controller coordinates Stop across the tree. |
| Run loop | [SessionExecution.RunAsync](../../source/backend/harness/execution/SessionExecution.Lifetime.cs#L91) and `AdvanceAsync` | Claim a request, run it, then claim more, wait for background work or finish. Join owned tasks and Stop callbacks outside the session lock. |
| Model request | [SessionLoop](../../source/backend/harness/execution/SessionLoop.cs) and [SessionExecution.ExchangeAsync](../../source/backend/harness/execution/SessionExecution.cs) | The loop requires an accepted, successful response before dispatching tools. The main exchange handles preparation, overflow and one tool-free replacement for oversized output. |
| Stream and transport | [LlmResponseRunner](../../source/backend/harness/execution/LlmResponseRunner.cs) and [ProviderRequests](../../source/backend/harness/providers/ProviderRequests.cs#L52) | The runner consumes and closes a stream; the provider handles connection health, attempts and transport fallback. A stream can retract provisional output before yielding a replacement. |
| Tool call | [SessionToolExecution.RunBatchAsync](../../source/backend/harness/execution/SessionToolExecution.cs#L64) and [ToolInvoker](../../source/backend/harness/execution/ToolInvoker.cs) | Claim before invocation. Foreground calls join the batch; background calls remain owned. Title and pruning reuse the invoker and turn loop without owning a separate session. |
| Execution writes | [SessionExecutionRecorder.RecordChangeAsync](../../source/backend/harness/execution/SessionExecutionRecorder.cs) | Check authority under the lock, save, then publish the change. A stale execution may not update its replacement. This is durable application state, not the diagnostic log. |

**Back to the reader.** [RecordOutputAsync](../../source/backend/harness/execution/SessionExecutionRecorder.cs#L112) appends a segment before `PublishChange`. [TranscriptSyncPublisher](../../source/hosting/server/transcript-sync/TranscriptSyncPublisher.cs#L111) schedules projection separately from the writer. `TranscriptProjectionReader` reads a bounded window; snapshot or delta frames reach the client via server-sent events. [TranscriptSync](../../source/ui/sessions/transcript/TranscriptSync.ts#L549) stages them for the viewport. Keep the separation: a slow view must not hold up execution writes.

**Scheduled dispatch failure.** `DispatchPromptsAsync` reports a [redacted local event](error-handling-plan.md#approved-local-diagnostics-pilot) after releasing the lock and handling any registered start. It does not retry or infer a commit. This failure is different from a rejected enqueue or a later provider failure.

## Migration and verification

### Session core — decided

Keep the [existing session hierarchy](../architecture/sessions.md#session-core). The registry, shutdown and transcript sync need a common type for primary and subagent sessions. Title and pruning need the same turn safeguards, not that lifetime. Share `SessionLoop` by composition. The map above describes the current code, not the [target execution owners](../architecture/execution.md#session-execution).

**Title-save fault reproduced at `1dd94c28`.** Hold a scripted main request and reject a title update in SQLite. Failure to save a generated title requested cancellation immediately. After ordinary generation failure, the same rejection saving a fallback left the main request running until the test released it. Both cases required recovery. The [separate correction before D1](implementation-evidence.md#d-share-the-turn-not-the-lifetime) signals the same fatal outcome for either save failure, without retrying or hiding the cause.

**Implementation order and checks:**

1. **Move session-specific choices first.** `SelectTitlePrompt` now belongs to [primary](../../source/backend/harness/sessions/PrimarySession.cs) and [subagent](../../source/backend/harness/sessions/SubagentSession.cs) sessions. Check the first user prompt versus the child's assignment, not its inherited quote. Keep public commands stable; remove unnecessary forwarding through `SessionBase`.
2. **Separate waking from reporting a tool outcome.** [Title completion](../../source/backend/harness/execution/SessionExecution.cs) now asks the [live recorder](../../source/backend/harness/execution/SessionExecutionRecorder.cs) to recheck readiness. A resumed run can reuse both the execution ID and history revision, but not the recorder. Hold a title open during main output and steering. Completing it alone must not send another request. Race it with a late tool result and deliver that result once. Stop must join cleanup. Generation failure permits fallback; a failed title save must retain its cause and stop work promptly.
3. **Prove the shared loop with primary and title.** Both now use `SessionLoop` for the acceptance check between `LlmResponseRunner` and `ToolInvoker`. Reject a response save in each path and verify that no tool runs. Keep one correction for an invalid title, isolated histories, tool offers and usage attribution. Return the turn outcome to the execution owner; do not move waits, settlement or recovery into the loop. Keep one-shot summaries outside the loop.
4. **Consolidate execution ownership.** The [live execution](../../source/backend/harness/execution/SessionExecution.Lifetime.cs) now owns Stop and settlement directly. The separate driver and its forwarding methods are gone. The [shared turn](implementation-evidence.md#d-share-the-turn-not-the-lifetime) checks acceptance before dispatch. Test a child's final report, pending callbacks, a saved pause without a live owner, restart on either side of the send marker and a stale callback after resuming the same execution ID. Narrow the recorder and scheduler separately before renaming them.
5. **Extend to pruning.** Preserve [prepass timing and inheritance](../architecture/context.md#pruning), ordinary context reuse, parallel category selection, instruction-only overflow retries and distinct `PruningCategory<T>` fallbacks. Compare first Send, follow-up and prepass costs against the original paths, including provider calls and storage transactions.

Use the existing local suites as starting points: `StartingPrepassTests`, `SubagentRunTests`, `AuxiliaryRecordingTests`, `BackgroundToolExecutionTests`, `SessionStopTests`, `SessionShutdownTests`, `PausedExecutionRecoveryTests` and `AutomaticCompactionTests`. Check behaviour rather than the names of the internal owners.

### Session input storage — decided

1. Move transaction composition from [SessionInputs](../../source/backend/harness/sessions/inputs/SessionInputs.cs) into `SessionInputStorage.SubmitUserMessage`. Reuse the existing pause and transaction logic. Keep live execution decisions in the session. Verify a failed write rolls back all related records and a lost acknowledgement returns the saved receipt on retry.
2. Apply the same boundary to `QueuePrompt`, `DispatchPrompts` and `Continue`. Check that a queued prompt survives restart, a repeated Continue cannot resume a later pause, and shutdown cannot race a new start. Inject a publication failure after commit: the receipt must survive without a provider call.
3. The session's `CreateNextRequest` path now uses the existing [storage transaction](../../source/backend/harness/storage/execution/SessionExecutionStorage.cs) via `store.SessionExecutions.CreateRequest`. Keep preparation outside both locks; only tests have an eager helper. Check a late tool result against the next request and restart.

### Storage review — decisions and follow-up

- **Keep** SQLite, its concurrency model and migrations. Preserve stored enum values and JSON formats when refactoring.
- **Temporary tool output:** keep disposable files in OS temporary storage. Leave cleanup to the host without assuming a retention period or guaranteed deletion. Create files with owner-only access. Check Bash, web reads, browser snapshots and the shared output limit under permissive defaults.
- **Keep build switching as is for now.** On a disposable profile, closing a chat between checkpoint and rollback deleted its unique user, tool and Markdown images. After [restore](../../source/hosting/server/build-management/BuildHostRestore.cs) and restart the database references returned, but not the files. Keep preserved shared images until the last referencing chat closed. Avoid closing chats during an unconfirmed trial. Revisit this limitation when planning distribution and automatic updates: deferring deletion would require compatible candidates, while a supervisor snapshot would touch every image on each switch.

### Send acknowledgement — decided

Keep pending requests local to the browser tab. Reload checks the saved submission ID; only explicit Retry resends the original request. Other clients can read the conversation without inheriting the pending request.

For direct Send and queued prompts, [submission routes](../../source/hosting/server/SessionRoutes.cs) distinguish malformed bodies and known validation errors from uncertain outcomes. An unexpected `ArgumentException` or `JsonException` from Core is not proof of bad input. A missing receipt is not a refusal.

### Browser transcript — decided

The [browser responsibilities](../architecture/transcript.md#browser-responsibilities) now use named navigation options and one coverage calculation. Staging stays with the viewport: moving it to a hook would require sharing most of the state needed to cancel a superseded handoff. No second cache or protocol change.

### UI reliability and performance

1. **Damaged drafts.** [WorkspacePersistence](../../source/ui/workspace/WorkspacePersistence.ts) isolates a bad overlay when the root is valid. The affected chat reverts to its last full snapshot. Invalid roots and failed storage reads still require different recovery paths.
2. **Title bursts.** [Incoming titles](../../source/ui/workspace/useSessionEvents.ts) update immediately. The [workspace](ui.md#workspace-composition) batches generated-title cache writes only. Drafts and command journals remain synchronous.
3. **MCP acknowledgements.** If Connect or Reconnect may have started, [McpSettingsController](../../source/ui/mcp/McpSettingsController.ts) reports an unknown outcome, clears the credential and refreshes the server list once. Neither absence nor a pre-existing entry proves what happened. Do not repeat the POST. Keep specific errors for confirmed rejections.

### Preference updates across clients — keep as is

Keep the existing refresh behaviour and collection writes. Two clients editing the same list can overwrite each other's changes, but there's no reported problem to justify new server events or per-item commands. Revisit if concurrent edits cause lost changes in practice.

### Profile secrets and integrations — decided

Keep the [profile key and recovery rules](../features/profile-secrets.md). An unreadable key is not a request to replace it or sign in again. Keep the existing provider, browser and MCP integration boundaries.

[ProfileSecrets](../../source/hosting/server/security/ProfileSecrets.cs) identifies pending initialization even when the five-second check has timed out. A visible [provider view](../../source/ui/profile-secrets/useProfileSecrets.ts) follows that attempt with [bounded status reads](../features/profile-secrets.md#startup-and-availability). This is not a vault retry or a general cross-client watch.

### Launchers, CLI and packaging — decided direction

Urd is a server. The browser and VS Code are clients. Keep [simple startup and profile ownership](../releases/guide.md#profiles-and-activation). One source/master root owns the build catalogue; generated `builds/<id>` folders are immutable runnable versions, not separate installations. Portable distributions include their own source and build layout. The cross-platform contract is one user-visible behavior for Windows, macOS and Linux, including build and hot-swap outcomes; native OS plumbing is acceptable where needed. Cross-publishing or portable fixtures do not establish native qualification.

| User action | Target and result |
| --- | --- |
| First normal launch or install | Add reversible per-user `urd` PATH entry if needed. The stable entry points at the build whose supported launcher most recently reached readiness; switching back by rollback restores the confirmed target. Never replace an unrelated command. |
| Build / stage | `urd build` creates an immutable `builds/<id>` on every platform. Windows places that build's `Start.exe` inside the folder. Staging neither launches the build nor changes the running app or CLI target. |
| Status, open, logs, settings | Use verified local IPC for the selected profile, not the current directory or the copy that first registered the command. Preserve OS-backed peer and exclusive-profile-lease checks; missing proof means unknown. |
| Start | If already running, report the verified origin. Otherwise resume the last successfully ready and confirmed launch with its stored options. Never select the newest staged build just because it exists. If no eligible launch is recorded, require the user to launch the chosen `Start.exe`, `Start.sh` or standalone host first. |
| Stop or restart | Support only portable-launcher and standalone-host launches, not raw servers or managed services. Drain cleanup safely; roll back an unconfirmed trial first. Stop leaves the profile stopped; restart returns to the confirmed build. Do not report success from a departing server's acknowledgement. |
| Switch, keep or rollback | Use a standalone `Host.sh` / `Host.ps1` to trial an immutable build, confirm it or restore the confirmed build. `Host.sh --standalone` and `Host.ps1 --standalone` use the same build layout and user-visible behavior. |
| Test, build or package | Use the current checkout or explicit `--source`. Build does not activate; `package` captures a clean local commit. |

**Running-copy trust.** Use local discovery to find a verified running copy. It does not need separate build approval. Require OS-backed evidence tying the responder to this user and the selected profile, plus protocol and origin validation. A matching PID and profile in a reply are not evidence: in a Linux experiment a second responder repeated those fields while the real owner held the lock. This decision does not authorize launching an arbitrary stopped build.

**Stopped profiles.** `urd start` uses a prior successful ready/confirmed launch and its saved options; it does not infer a new target from the newest output. Without eligible prior state, the user starts the selected launcher explicitly. Do not add a second build catalogue or bypass an OS service manager. [BuildHost](../../source/hosting/server/build-management/BuildHost.cs) may initialise `CurrentBuildId` before the child is ready; this is not proof that the build reached readiness. Neither failed discovery nor an apparently free profile lock establishes that no manager is responsible.

**Compatibility constraints.** Preserve [Windows copy selection](../../source/hosting/launcher/Program.cs), PortableGit, tray handoff and the [sidebar](../../source/vscode/launcher.js) invoking the selected `Start.exe --no-open` with only the loopback origin on stdout. Each Windows build has its own `Start.exe` in `builds/<id>`; do not restore mutable `staged/` promotion. Keep [Start.sh](../../Start.sh) in the foreground with terminal signals and the current [readiness record](server.md#run). Keep CLI output separate.

**Command registration.** Register a stable per-user shim once, with Windows using the user PATH and Unix using `~/.local/bin` plus supported shell startup files. Successful launch readiness retargets it to the serving build; `urd build` and explicit setup/repair do not retarget a valid command. Rollback restores the confirmed target. Exclude isolated and explicit-profile launches, managed services and opt-outs from permanent setup. Do not overwrite an unrelated command. Use OS-specific path and process mechanisms only where required to preserve the shared behavior.

**Lifecycle verification.** `Start.exe` / `Start.sh` portable launches and a source-root `Host.sh --standalone` / `Host.ps1 --standalone` expose the same lifecycle outcomes. The Host scripts need one successful build first. A readiness record does not by itself verify files on disk, another launch outside the host, or who controls a stopped profile. Native Linux x64 runtime coverage exists; Windows and macOS native discovery, lifecycle and hot-swap qualification remain open. A successful database rollback is [not a full file restore](#storage-review--decisions-and-follow-up). Do not report deleted images as recovered.

### Tool migration

Test the [dispatch design](../architecture/execution.md#tool-dispatch) independently of the loop extraction. Use local, owned profiles. Start with `read` and its family variants before migrating other built-ins.

1. **Separate definitions from calls.** Run two reads concurrently with different paths and cancellation tokens. Verify distinct instances and progress, shared resource ownership and unchanged queue order. Check `wake: false`, omitted `wake` and explicit null in `AskAgentSchedulingTests`; reject unavailable, unoffered and revoked calls without effects. Confirm title and pruning cannot invoke session operations. Page a `web_read` across calls without refetching or sharing cursors between sessions.
2. **Compare declarations before switching generators.** [Matching](../../source/backend/harness/providers/openai/AgentToolDeclaration.cs#L10-L13) compares descriptions and raw schema text. Reopen old snapshots in `StartingContextSessionTests` and cover [existing compatibility failures](harness-audit.md#1-upgrading-a-built-in-tools-schema-or-description-breaks-that-tool-in-existing-sessions-until-compaction): required-to-optional `includeUserInput`, the `list_agents` wording change, legacy Bash timeout and family switches. Verify known safe mappings, rejection of incompatible definitions and unchanged history. Do not relax live authorisation to pass this test.
3. **Exercise the boundaries.** Race Stop before invocation, during staging, after publication and during pruning. Check actual file contents and recorded outcomes. Cancel a queued mutation between two others; a later read must still wait. Check [alias wording](error-handling-plan.md#file-tool-aliases), held cleanup, failed result saves and resumed subagents without duplicate effects. Compare allocations and latency for a normal call and a full batch.

**Question delivery:** reproduce [issue 13](harness-audit.md#13-answer_agent-is-offered-unconditionally-and-cancelled-questions-keep-stale-answer-cues) with both protected and pruned catalogues. Check `answer_agent` against the question presented to that request, including cancellation and compaction. Keep the execution-time rejection of late answers even if the offer is narrowed.

### Send marker — verify before moving request ownership

**Reproduced at `ae7d9efc`.** With delegation enabled, hold the client factory or the delegation eligibility check in [request preparation](../../source/backend/harness/execution/SessionExecution.cs), Stop, reopen the store and end the paused run. Neither case called the scripted main chat client. In the first case the input was pending on reopen and then reported as not sent. In the second, the attempt was already committed: input remained in history and was not offered as unsent. This demonstrates a difference in placement, not lost history or proof of delivery.

**Fixed separately before C3 (`cd8d3456`).** The eligibility check finishes before the [guarded commit](../architecture/execution.md#send-attempt-and-result-recording). Repeating both interruptions left the submission pending on reopen and reported it as not sent on ending the pause. A failed commit still prevents contact. Once the attempt commits, keep the input in history even if contact is uncertain. Do not replay it.

### Conversation history query

[LlmContextReader.ReadRows](../../source/backend/harness/storage/execution/LlmContextReader.cs#L39) now uses `WITH requests AS MATERIALIZED` to share eligible request metadata across the branches and final join. Keep history capture inside the request claim transaction and message preparation outside it. This optimisation does not depend on splitting the reader into separate classes. Measure the complete claim, not just query CPU, when changing request ownership.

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
4. **Keep transport details out of sessions.** [ModelRun](../../source/backend/harness/providers/ModelRun.cs) attaches main-request options. [ModelConversation](../../source/backend/harness/providers/ModelConversation.cs) owns the shared conversation key. Neither summary accounting nor a standalone request grants access to the parent's continuation. Preserve wire behaviour and fallback boundaries across executions and connection generations.

**Who discards an unsuccessful reply?** A transport retry uses `LlmResponseRunner` and `LlmResponseAccumulator.RetractAsync` while the stream is live. Oversized output takes a different path in `SessionExecution` after the runner returns. Both use `SessionExecutionRecorder.RetractResponseAsync`. Only the stream has live drafts and an accumulator to reset; the replacement also changes the next request's available tools. Keep the shared durable retraction and distinct retry decisions. Existing checks: `InterruptedAttemptRetractsBeforeRetryAndNeverDispatchesItsTools` and `OversizedResponseDuringBackgroundWorkGetsOneReplacement`.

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
