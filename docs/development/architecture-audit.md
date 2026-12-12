# Urd architecture audit and implementation plan

This is a plan for a design review, not a list of confirmed defects or approval to rewrite Urd. The goal is to make the next few years of changes easier to reason about. The [error-handling plan](error-handling-plan.md) provides the first concrete test of the design. Behavioural investigations can supply examples; they do not substitute for reading the code.

## Agreed direction

Follow a request through the [session and shared turn](../architecture/sessions.md#session-loop),
[context preparation](../architecture/context.md#sessioncontextmanager), [execution owners](../architecture/execution.md#session-execution)
and [tool dispatch](../architecture/execution.md#tool-dispatch). Those guides own the decisions.
The source map below describes existing code; the checks here guide migration, not a second design.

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

### Tool migration

Test the [dispatch design](../architecture/execution.md#tool-dispatch) independently of the loop extraction. Use local, owned profiles. Start with `read` and its family variants before migrating other built-ins.

1. **Separate definitions from calls.** Run two reads concurrently with different paths and cancellation tokens. Verify distinct instances and progress, shared resource ownership and unchanged queue order. Check `wake: false`, omitted `wake` and explicit null in `AskAgentSchedulingTests`; reject unavailable, unoffered and revoked calls without effects. Confirm title and pruning cannot invoke session operations. Page a `web_read` across calls without refetching or sharing cursors between sessions.
2. **Compare declarations before switching generators.** [Matching](../../source/backend/harness/providers/openai/AgentToolDeclaration.cs#L10-L13) compares descriptions and raw schema text. Reopen old snapshots in `StartingContextSessionTests` and cover [existing compatibility failures](harness-audit.md#1-upgrading-a-built-in-tools-schema-or-description-breaks-that-tool-in-existing-sessions-until-compaction): required-to-optional `includeUserInput`, the `list_agents` wording change, legacy Bash timeout and family switches. Verify known safe mappings, rejection of incompatible definitions and unchanged history. Do not relax live authorisation to pass this test.
3. **Exercise the boundaries.** Race Stop before invocation, during staging, after publication and during pruning. Check actual file contents and recorded outcomes. Cancel a queued mutation between two others; a later read must still wait. Check [alias wording](error-handling-plan.md#file-tool-aliases), held cleanup, failed result saves and resumed subagents without duplicate effects. Compare allocations and latency for a normal call and a full batch.

**Question delivery:** reproduce [issue 13](harness-audit.md#13-answer_agent-is-offered-unconditionally-and-cancelled-questions-keep-stale-answer-cues) with both protected and pruned catalogues. Check `answer_agent` against the question presented to that request, including cancellation and compaction. Keep the execution-time rejection of late answers even if the offer is narrowed.

### Send marker — verify before moving request ownership

At `2c2215f1`, [request preparation](../../source/backend/harness/execution/SessionExecution.cs#L464-L493) marks the attempt before awaiting delegation eligibility and projecting messages. This leaves a possible cancellation gap, not proof of provider contact or a reproduced loss. Extend `SendAttemptPlacementTests` to hold that check, Stop and reopen. Verify pending input before the marker and retained placement after it. Keep cancellable preparation ahead of the [guarded commit](../architecture/execution.md#send-attempt-and-result-recording); check question presentation and context activation before moving it. A failed commit must prevent provider contact.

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

**What does the provider need to know about its caller?** There are two distinct concepts hiding behind session IDs:

- **Local ownership.** [UsageContext](../../source/backend/harness/usage/UsageContext.cs) carries session and execution IDs and purpose, but also the pause/resume callback, wait reporting and prompt-cache state. `ProviderRequests.GetStreamingResponseAsync` reads it to decide whether it can wait for resume. `SessionExecution` knows the model request ID; `UsageContext` does not.
- **Participation in the conversation.** [SessionExecution.SendLlmRequestAsync](../../source/backend/harness/execution/SessionExecution.cs#L478) separately sets `OpenAIInferenceClient.SessionIdProperty`. [AnthropicRequest](../../source/backend/harness/providers/anthropic/AnthropicRequest.cs#L28) checks that OpenAI key to enable conversation caching without sending the ID to Copilot. [ChatGptSocketRun](../../source/backend/harness/providers/openai/ChatGptSocketRun.cs#L30) uses a session ID for the socket header and reuse scope. [ConversationRunner](../../source/backend/harness/execution/ConversationRunner.cs#L133) attributes auxiliary work to the parent without setting the conversation key.

A seemingly tidy substitution of the accounting ID for the conversation key could change caching or disclose an ID on the wrong path. Review a provider-neutral way to express conversation participation explicitly, not by inferring it from local ownership. A small change would move the option behind a named conversation operation and leave the rest alone. A larger change would also move wait/resume callbacks out of usage accounting into the provider request contract. Compare the two against normal chat, auxiliary calls, compaction and standalone model tests. Preserve existing wire behaviour; never forward diagnostic metadata.

### Class comparison for owner review

**Agreed:** `UsageAttribution` describes which session, execution and purpose incurred model usage. Attribution alone must not enable conversation caching or send a local identifier to a provider. Reserve “context” for model context where possible. The other names and class boundaries below remain provisional.

The initial sketch used `ProviderRequest.ForTitle`. [ProviderRequest](../../source/backend/harness/providers/ProviderRequest.cs) already owns cancellation and cleanup. Leave it alone. Titles are one of several purposes of the auxiliary runner; the provider should not need a new factory for each one.

| Today | Suggested shape |
| --- | --- |
| `UsageContext` contains attribution plus resume, wait reporting and prompt-cache monitoring. | `UsageAttribution` keeps session ID, execution ID and purpose. `UsageObservation` still records usage per attempt, not per logical request. |
| `SessionExecution`, `ConversationRunner` and `HistoryCompactor` populate internal options separately. | One internal `InferenceContext` carries the usage attribution, logical request ID when available, explicit conversation participation and existing optional callbacks/cache observation. Attach and remove it at the `IChatClient` boundary. No storage, retries or logger on this type. |
| `ProviderRequests` reads resume behaviour from usage accounting. `UsageStream.PrepareOptions` extracts the context. | `ProviderRequests` reads the call context and hands accounting only the attribution. Keep the current options copy and strip internal metadata before transport. Check public `UsageContext` callers before changing compatibility. |
| `AnthropicRequest` checks an OpenAI option. `OpenAIInferenceClient` reads the same key for diagnostics and conversation behaviour. | Pass Anthropic an explicit cache choice. Give ChatGPT its conversation session ID only for a conversation. Allow diagnostics to use local identity without changing the wire request. |

Illustrative construction at existing sites, omitting callbacks. Use the existing `ExecutionIdentity` instead of passing adjacent GUIDs. Only `ForConversation` enables conversation behaviour; attribution alone never does.

```csharp
// SessionExecution
var context = InferenceContext.ForConversation(Identity, request.RequestId);

// ConversationRunner: title, pruning, etc.
var context = InferenceContext.ForAuxiliary(parent.Identity, requestId, purpose);
```

Compaction has a parent execution but no separate `LlmRequest` ID at the current call site. Standalone tests may have neither. Do not invent IDs. Compare this proposal with the smaller option of moving only the conversation marker to a neutral owner: less churn, but accounting would still participate in pause/resume. Avoid growing `InferenceContext` into a bag of unrelated services. Verify that the same session can run main and auxiliary work without sharing conversation transport behaviour.

**2. Who discards an unsuccessful reply?** A transport retry uses `LlmResponseRunner` and `LlmResponseAccumulator.RetractAsync` while the stream is live. Oversized output takes a different path in `SessionExecution.SendLlmRequestAsync` after the runner returns. Both already call `SessionExecutionRecorder.RetractResponseAsync`; both also handle activity and output estimates. Compare what must be reset together with what is unique to a live stream. Do not merge different retry policies just because cleanup overlaps. Existing checks: `InterruptedAttemptRetractsBeforeRetryAndNeverDispatchesItsTools` and `OversizedResponseDuringBackgroundWorkGetsOneReplacement`.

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
