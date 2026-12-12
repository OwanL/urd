# Harness & Guidance Audit (2026-12-11)

Actionable backlog of harness, tool, and guidance defects identified from recorded Urd sessions, `errors.jsonl`, live behavior observed during the audit session itself, and static code inspection against HEAD **`8dfaf796`**.

User-caused issues (e.g., launching parallel agents editing the same branch) and already-fixed bugs (e.g., caller self-ask in `758d9beb`, silent Bash timeout wording in `48d9a3ff`) are excluded from the numbered items.

## Audit Scope & Counting Caveats

- **Data inspected (read-only):**
  - Live profile DB: `~/.local/share/urd/profile/urd.sqlite` (actively changing during inspection; counts below use pre-audit cutoffs or explicit snapshots excluding the audit session `1ddc56fe-4c0c-4c54-bb70-5aab713a98a0` and its descendants, except where live audit-session behavior is explicitly noted).
  - Dec 9 backup DB: `~/.local/share/urd/profile-backup-20261209-OzlXYl3p/urd.sqlite` — **only the 20 sessions absent from the live `sessions` table** (to avoid double-counting the 56 overlapping sessions).
  - Error log: `~/.local/share/urd/profile/errors.jsonl` (snapshot at `2026-12-11 02:25:40 UTC`, 732 valid records).
- **Pre-audit tool census (cutoff `2026-12-11 02:24:40 UTC`, calls with recorded `started_at`):**
  - Live: **3,070 execution tool calls** + **31 auxiliary reads** (all auxiliary reads completed).
  - Backup-only: **251 execution tool calls** + **15 auxiliary reads** (no `web_read`/`web_search`/`browser` calls in backup-only).
  - `execution_tools.outcome` mapping (`source/backend/harness/execution/SessionExecutionResult.cs:14-17`): `0` = Completed, `1` = Cancelled, `2` = Failed. Note that `Completed` does not guarantee useful output.
- **Cost context:** Live recorded spend including `closed_usage_totals` aggregates was **$446.58 across 52,423 requests** (conversation: **$440.23 / 98.6%**). Retained detailed rows covered **$15.21 / 2,692 requests** because closing sessions deletes detailed transcript and usage rows; retained detailed findings cannot be extrapolated as lifetime totals.
- **Serving build vs HEAD:** The running worker during inspection reported a dirty build based on `5acbdcd4`. Every root cause below was verified directly against committed HEAD **`8dfaf796`**.

---

## High-Impact Harness Bugs

### 1. Upgrading a built-in tool's schema or description breaks that tool in existing sessions until compaction

- **Evidence:**
  - All **5 live `subagent` failures** returned `Tool 'subagent' no longer matches its offered definition.`
  - In **Google Sign-In Status**, retrying `subagent` with both `includeUserInput: true` and `includeUserInput: false` failed.
  - In **Lighthouse Fix Priorities**, 3 `subagent` calls failed within 4 seconds; after compaction created a new starting-context boundary, 2 `subagent` calls succeeded.
  - The saved declaration in those sessions required `includeUserInput`, whereas commit `54c5ede4` made `includeUserInput` optional.
- **Root cause (HEAD `8dfaf796`):**
  - `source/backend/harness/tools/runtime/ToolCatalog.cs:32-45` (`Restore`) preserves frozen same-name tool declarations saved in the session's starting context.
  - `source/backend/harness/execution/ToolInvoker.cs:29-32` rejects execution whenever `!AgentToolDeclaration.Matches(tool, offered)` (`providers/openai/AgentToolDeclaration.cs:10-13` checks exact declaration match, including description and schema).
  - `source/backend/harness/storage/sessions/StartingContextStorage.cs:118-127` (`ReadTool`) only shims an older `subagent` schema that had a `context` property. It does not refresh schemas where `includeUserInput` was required, nor does it handle description-only changes.
  - **Predicted same failure:** Commit `758d9beb` changed `list_agents`'s description; existing sessions with pre-`758d9beb` boundaries are exposed to the exact same mismatch failure (not yet observed in the census).
- **Suggested fix:**
  - Refresh/reconcile compatible built-in tool declarations when restoring a starting-context boundary (while keeping the invocation guard for genuinely incompatible or removed tools).
  - Add a regression test that reopens and invokes tools on an owned profile containing an older starting-context boundary without requiring compaction.

### 2. `ask_agent(wake: false)` deadlocks a finishing subagent against a parked parent

- **Evidence (observed live in this audit session `1ddc56fe-4c0c-4c54-bb70-5aab713a98a0`):**
  - At `2026-12-11T02:26:33Z`, child `Urd Session Audit` called `ask_agent(recipient: "parent", wake: false, ...)` to send a non-blocking caveat while the parent was parked waiting for its 4 background subagents.
  - Because `wake: false` does not wake a parked recipient, the parent never received the question.
  - The child finished its work but could not finish its delegation because the non-waking ask remained a pending background call.
  - 21 seconds later (`02:26:54Z`), the child had to send a second `ask_agent(recipient: "parent", wake: true, background: true)` saying: `"Please answer my prior opportunistic ask when convenient; it remains pending, and I need to finish this delegation."`
- **Root cause (HEAD `8dfaf796`):**
  - `source/backend/harness/tools/runtime/AskAgentTool.cs:18,24-27` documents `wake: false` as *"an opportunistic background ask that may never be answered"* and forces it into background execution via `ForcesBackground(...) => wake == false`.
  - That registers the call in `PendingToolCalls`, which blocks subagent completion (`source/backend/harness/context/guidance/SubagentSessionGuidance.cs:11`: *"Before your final report, finish or cancel outstanding task work, including background calls... A reply while calls remain pending is a wait, not task completion"*).
  - There is no targeted single-call cancel tool (`cancel_pending_calls` cancels all other pending calls), so a finishing subagent with an unanswered `wake: false` ask has no clean way to exit without cancelling all other work or waking the parent.
- **Suggested fix:**
  - Either allow `wake: false` asks to auto-retire/cancel when the asking subagent submits its final reply (so opportunistic asks never block delegation completion), or support cancelling a specific pending call ID.
  - Review whether `ask_agent` even needs `wake: false` if callers cannot fire-and-forget safely.

### 3. Shared 2-slot browser pool and 10s admission timeout turn parallel web batches into mass failures

- **Evidence:**
  - **48 slot timeouts** (`Timed out waiting for a browser slot.`) in the live pre-audit census: **35** in `web_read` (out of 622 calls / 182 failures) and **13** in Bing legs of `web_search` (out of 173 calls / 12 hard failures).
  - All 48 timed out after ~10 seconds; **46 of 48** occurred in requests that issued more than 2 web calls in the same turn.
  - One 10-call `web_read` batch produced 4 successes and 6 slot timeouts.
  - All **12 hard `web_search` failures** combined a Bing browser-slot timeout with You.com throttling.
- **Root cause (HEAD `8dfaf796`):**
  - `source/backend/harness/tools/web/browser/WebBrowser.cs:7,27-46` uses `new SemaphoreSlim(2)` shared across both `web_read` and Bing `web_search`, with a **10-second** admission wait (`slots.WaitAsync(TimeSpan.FromSeconds(10), ...)`) while each acquired page can hold a slot for up to **20 seconds** (`deadline.CancelAfter(TimeSpan.FromSeconds(20))`).
  - Commit `09abf0e0` removed immediate queue-full rejection, but did not fix slot starvation under batching.
  - Directly conflicts with `SharedAgentGuidance.cs`, which instructs agents to *"Request independent tool calls in a batch."*
- **Suggested fix:**
  - Increase concurrency and/or use bounded fair admission with a queue budget aligned to the per-page deadline (and consider separating or reserving capacity so `web_read` bursts do not starve `web_search`).
  - Report queue/admission wait time separately from page navigation timeout in tool results so agents know whether to retry later vs treat the URL as slow.
  - Test mixed `web_read`/`web_search` bursts and cancellation against an owned fixture.

### 4. Late background completions fold away the real answer behind a short addendum

- **Evidence:**
  - In **Lighthouse Fix Priorities**, the agent emitted its full set of recommendations while a background subagent was still running.
  - Over 2 minutes later, the subagent finished, Urd resumed the parent, and the parent emitted only a short addendum referencing the new result.
  - The transcript folded the earlier full recommendations and displayed only the short addendum. The user replied `?` and then `???` before the agent re-emitted the full backlog.
- **Root cause (HEAD `8dfaf796`):**
  - `source/backend/harness/storage/transcript/TranscriptFoldStorage.cs:61-88` unconditionally selects the last request's text message in the run as `answer_ordinal`.
  - `source/backend/harness/storage/transcript/TranscriptFoldPositions.cs:75-85` collapses everything before that anchor.
  - `PrimarySessionGuidance.cs` tells agents *"Earlier updates may be collapsed, so include anything the user needs to know or act on in the final response"*, but relying solely on model compliance fails when a background result arrives minutes later.
- **Suggested fix:**
  - Avoid collapsing substantial earlier assistant answers across a wait/resume gap, or visually keep earlier substantive answers accessible/unfolded when a late continuation is only a short addendum (and/or remind the resumed model that its prior response will be collapsed unless repeated).

### 5. `cancel_pending_calls` bypasses the non-cancellable safeguard on recovered cold delegations

- **Evidence (static code audit — durable-state impact not reproduced at runtime):**
  - `source/backend/harness/execution/SessionToolExecution.cs:120-126` marks recovered cold delegations `canCancel: false` with the comment: *"A cold delegation can be visible before its child subtree has a live owner. Only execution Stop can safely retire that saved edge; individual stop is unavailable."*
  - However, `StartBackgroundTool` (`SessionToolExecution.cs:145-166`) registers the call in `PendingToolCalls` with a fresh `CancellationTokenSource` without passing `canCancel`, using `canCancel` only in `RunBackgroundToolAsync`/`RunTrackedToolAsync` (UI/per-call stop).
  - `PendingToolCalls.RequestCancelOthers` (`source/backend/harness/tools/runtime/PendingToolCalls.cs:72-95`), invoked by `cancel_pending_calls`, cancels every entry in `PendingToolCalls` regardless of `canCancel`.
- **Suggested fix:**
  - Store `canCancel` on `PendingToolCalls` entries and exclude `canCancel == false` entries from `RequestCancelOthers` (while still letting full execution Stop cancel them via `RequestCancelExecution`).
  - Report any skipped non-cancellable calls clearly in `cancel_pending_calls` output.

---

## Token Burn, Latency Waste & Unproductive Loops

### 6. Polling and waiting loops persist (`list_pending_calls`, `bash sleep`, `bash true`)

- **Evidence:**
  - **`list_pending_calls`:** 84 live calls (pre-audit cutoff) + 23 backup-only calls. In live, **34 successive same-run checks** occurred less than 1 minute apart with an identical nonempty pending set (6 had nothing but status tools between checks; **9** occurred *even after* Urd appended its repeated-poll warning).
  - **Evading the warning via Bash no-ops:**
    - In **Prompt Queue Refetch Fix**, the agent polled `list_pending_calls` twice, received the repeated-poll warning, and then issued **6 literal `bash true` calls** with "still waiting" updates.
    - In **Screened CPU Task Pool**, the agent continued after warnings and issued **25 literal `bash true` calls**.
    - An older **Terminal-Bench Discovery** run checked the same two pending children roughly every 2 seconds.
  - **Foreground `sleep` instead of parking:** In a pre-audit live cohort, **28 of 29 foreground `bash sleep` calls ≥5s** started while owned background work was already pending, burning **641 tool-seconds** across 5 sessions.
  - Note: No evidence of Urd failing to auto-resume was found in any session; this is purely models failing to trust/follow passive waiting.
- **Root cause (HEAD `8dfaf796`):**
  - `source/backend/harness/tools/ListPendingCallsTool.cs:28-56` (added in `8e444aba`) appends a text nudge on repeat checks within 1 minute, but still returns the JSON listing and cannot detect Bash `sleep` or `true` polling.
  - The background-start receipt (`Background tool started: {"request_id":...,"call_id":...}. The result will be delivered separately.`) does not reinforce how to wait (end turn without tool calls).
- **Suggested fix:**
  - Add a short, direct waiting instruction to the background-start receipt (or first wait nudge): *"To wait, end your reply with no tool calls; do not poll or run sleep/no-op commands."*
  - Escalate repeated `list_pending_calls` checks (e.g., after the 2nd unchanged check, return only the warning without repeating the payload, or fail with a clear instruction).
  - Detect obvious foreground wait commands (`sleep`, `true`, `:`) in `BashTool` when owned background calls are pending and append a harness warning (while preserving legitimate sleeps when waiting on external processes/timers).
  - Expand `SharedAgentGuidance.cs:10-11` to explicitly prohibit `bash sleep` / `bash true` waiting loops while background calls are pending.

### 7. Large inline tool outputs (up to 50 KiB) bypass pruning and stay in model history

- **Evidence:**
  - In retained live tool results, **147 of 3,259 results were ≥16 KiB**, totaling **3.85 MB (~952k tokens)** before counting repeated re-transmission across subsequent turns in the same session.
  - `bash` accounted for **124 of the 147** large results.
  - One broad grep generated 11.22 MB; its capped spill preview still delivered **51,189 bytes (~12,845 tokens)** into ordinary history.
  - An unpaged file read delivered **51,184 bytes** inline.
  - Backup-only sessions contained 13 additional results ≥16 KiB.
  - Two of 23 live `find .. -name AGENTS.md -print` calls returned ~48 KB each of mostly permission errors.
  - Retained live input totaled **90.78M tokens** (93.4% measured prompt-cache hit share); oversized tool results still inflate repeated cached-input billing and accelerate compaction.
- **Root cause (HEAD `8dfaf796`):**
  - `source/backend/harness/execution/ToolInvoker.cs:77-82` applies `ToolOutputLimit` before `ToolResultPruner`.
  - `source/backend/harness/tools/runtime/ToolOutputLimit.cs:36-53` / `ToolOutputLimits.cs` allows up to **50 KiB** inline before spilling.
  - `source/backend/harness/tools/pruning/ToolResultPruner.cs:6-19` explicitly skips pruning when `output.Spill is not null`, or when `name` is `browser`, `read`/`Read`/`read_file`, or `ask_user`, or when `output.IsError` is true.
  - The 2,000-character truncation cap applies only to compaction prompts (`compaction/CompactionPrompt.cs:59-76`), not ordinary conversation history (`storage/execution/LlmContextReader.cs:175-200`).
- **Suggested fix:**
  - Use tighter, tool-specific inline budgets (especially smaller spill previews for `bash` and default paging for large `read` calls) while keeping the full output accessible via the spill file.
  - Consider allowing `ToolResultPruner` to collapse repetitive lines (like repeated `Permission denied` lines) before capping/spilling, and track token estimates alongside byte limits.

### 8. `web_search` silently degrades on You.com throttling, HTTP 307 redirects, and zero-hit partial results

- **Evidence:**
  - Of **160 completed live `web_search` calls**, **97 were partial** (one provider failed/degraded), including **2 completed searches with zero hits**.
  - You.com reported throttling in **99 calls** and returned HTTP **307** in **8 calls**.
  - For query `vancouver.shopdutyfree.com "lot no. 40" Canadian whisky`, You.com returned HTTP 307 while Bing returned 5 results ranked with an Auckland cocktail bar first; the call completed cleanly. (This proves a relevance/degradation failure, not the exact cause of Bing's ranking.)
- **Root cause (HEAD `8dfaf796`):**
  - `source/backend/harness/tools/web/search/WebSearchYou.cs:44-46,109-114` maps MCP `IsError` text to generic `WebSearchStatus.Failed` rather than recognizing throttling, and `CreateHttpClient()` (`WebSearchYou.cs:135`) sets `AllowAutoRedirect = false` without recording or handling 307 destinations.
  - `source/backend/harness/tools/web/search/WebSearchTool.cs:43-57` marks the tool call as `Completed` (non-error) whenever at least one source completes, even when the other source failed and the completing source returned 0 hits.
- **Suggested fix:**
  - Classify You.com MCP throttling text as `RateLimited` and apply a short bounded cooldown so bursts do not hammer a throttled endpoint.
  - Record a sanitized 307 redirect location in diagnostics without blindly following arbitrary redirects.
  - Make partial/degraded and zero-hit outcomes unmistakable in tool output (and consider failing when one provider errors and the other returns 0 hits).
  - Add query/result correspondence fixtures for Bing (checking locale/market parameters).

### 9. Skill prepass spends extra turns reading files mostly for skills it drops

- **Evidence:**
  - In retained live data, **25 of 119 skill selectors** issued tool calls to read full candidate `SKILL.md` files; **24 of the 28 reads** were for skills that the selector subsequently dropped.
  - Selectors that took read turns had **4.51s median latency vs 2.03s** without reads.
  - Across live + backup-only, the 35 post-read requests consumed **112,305 tokens ($0.09360)**.
  - 15 live selectors also received the inherited parent-context block, accounting for **$0.06797** of selector spend.
  - Note: These are observed extra turns; not every read is guaranteed unnecessary.
- **Root cause (HEAD `8dfaf796`):**
  - Candidate descriptions are already supplied in `source/backend/harness/context/pruning/PruningManifest.cs:29-38`, yet the selector has file-read tools attached and loops through `source/backend/harness/execution/ConversationRunner.cs:85-96,188-194`.
- **Suggested fix:**
  - Evaluate manifest-only selection when the candidate set is small and descriptions are unambiguous (escalating to file reads only when needed), and pass the concise task assignment rather than full inherited parent context by default.

### 10. Title-length validation (>25 chars) triggers retries on ~33% of titles

- **Evidence:**
  - **37 of 113 live** initial generated titles exceeded the 25-character maximum: 29 succeeded on the correction turn, and **8 still failed and fell back**.
  - Including backup-only, **40 correction turns** cost **18,707 tokens ($0.01274)** plus extra latency on session startup (which also delays `list_agents`/`ask_agent` addressability).
  - One backup-only title returned the exact same 26-character string twice before falling back.
- **Root cause (HEAD `8dfaf796`):**
  - `source/backend/harness/execution/TitleGenerator.cs:10-15,44-53` rejects any title longer than `TitleGuidance.MaximumCharacters` (25 Unicode scalars) and triggers a second model turn via `ConversationRunner.cs:65-82` before falling back in `SessionExecution.cs:398-415`.
- **Suggested fix:**
  - Deterministically trim/shorten an otherwise valid slightly-over-length title (e.g., clean word-boundary trim or modest cap relaxation) before spending a second LLM round-trip.

### 11. Duplicate active subagent delegations are not prevented or warned on

- **Evidence:**
  - In a backup-only review session, a child agent launched the **exact same backend assignment 4 times** and the **exact same UI assignment 3 times** while the original delegations were still running.
  - The 5 duplicates burned **27 usage requests (~$0.0401 across 22 priced rows)** before being cancelled.
- **Root cause (HEAD `8dfaf796`):**
  - `SubagentTool` / `SubagentRuns` performs no check against active sibling delegations in the same parent session.
- **Suggested fix:**
  - Warn (or reject unless an explicit flag/difference is provided) when a session attempts to spawn a subagent with an identical task prompt and bucket to an already-active child.

### 12. Repeated instruction/skill reads across subagent families

- **Evidence:**
  - Exact same-session rereads were modest (10 results / 65.3 KB live; 3 / 4.0 KB backup-only), but **across session families**, the live sample contained **173 exact repeated file reads totaling 1.03 MB (~222k tokens)**.
  - One session family read `AGENTS.md` **37 times** and the `diagnose` skill **37 times**.
  - Caveat: Separate children legitimately need authoritative instructions, so not all of this is pure waste.
- **Root cause (HEAD `8dfaf796`):**
  - `ToolResultPruner.cs:6-19` operates per single tool result and skips reads; children re-read shared project/skill documents independently.
- **Suggested fix:**
  - Explore deduplicating identical reads within a session (returning a compact pointer to the earlier turn if unchanged) and consider how shared instruction/skill context is inherited by children without blindly omitting needed guidance.

---

## Tool Contracts, Errors & Agent Messaging Friction

### 13. `answer_agent` is offered unconditionally, and cancelled questions keep stale answer cues

- **Evidence:**
  - **7 live `answer_agent` failures** + **1 backup-only failure** returned `There is no current question to answer.`
  - Example: **Chat Switch Layout Jump** called `answer_agent` to send unsolicited review feedback, failed, and then succeeded with `ask_agent` 4 seconds later.
  - In another live case, an ask was presented, cancelled, and answered 1 second later; `answer_agent` correctly rejected the late answer, but the model had no cue in history that the question had been cancelled.
- **Root cause (HEAD `8dfaf796`):**
  - `source/backend/harness/sessions/SessionToolCatalog.cs:37-43` unconditionally includes `new AnswerAgentTool()` in `shared` tools even when no question is active—making the dynamic-add guard in `source/backend/harness/execution/SessionExecution.cs:472-473` (`if (presented && answerAgentDeclaration is { } answer && offeredTools.All(...))`) mostly ineffective for new sessions.
  - `source/backend/harness/storage/execution/LlmContextReader.cs:178-188` renders historical `AgentQuestion` rows using `AgentQuestionContext.Describe(...)` (`[QUESTION FROM ... Reply with answer_agent...]`) without distinguishing cancelled or already-resolved questions.
- **Suggested fix:**
  - Remove `AnswerAgentTool` from the always-present default starting-context tools (or hide it via `offeredTools` whenever `!presented`), relying on `SessionExecution.cs:472-473` to expose it only when an active question is presented (keeping the broker check in `AgentQuestions.cs:187-213`).
  - Render cancelled/resolved agent questions distinctly in history so models do not attempt to answer dead questions.

### 14. Background `subagent` returns no addressable handle, and subagents misuse `ask_agent` for FYIs/nagging

- **Evidence:**
  - **21 live `ask_agent` failures** (pre-audit cutoff): 10 finished recipients, 5 unknown titles, 3 foreground-ancestor deadlock rejections, 2 wrong `recipient_name` parameter names, and 1 self-ask (pre-`758d9beb`).
  - Example: an agent guessed a recipient title, called `list_agents`, then called `ask_agent` with the exact title 4 seconds later—by which time the recipient had already finished.
  - **Observed live in this audit session:**
    - `Urd Session Audit (2)` failed an `ask_agent` call (`outcome=2`) guessing `"Compaction and Failure Audit"` before the child's actual title (`"DB Compaction Audit"`) resolved.
    - Two parallel audit children received identical generated titles (`Urd Session Audit` and `Urd Session Audit (2)`), obscuring which child was which.
    - **3 of 4** subagents sent mid-run `ask_agent(recipient: "parent")` FYIs (non-questions about live DB counts changing), waking/interrupting the parent, because `SubagentSessionGuidance.cs:9` says *"Contact the parent via ask_agent only if you are blocked, need clarification, or find it is working under incorrect assumptions."*
    - One subagent (`Urd Tool Error Audit`) spawned 4 sub-subagents and then sent **8 foreground `ask_agent` nagging messages** (`"Please return findings promptly"`, `"Please finalize now"`) across 90 seconds instead of letting them finish, plus an extra `ask_agent("parent", "Key findings ... Full report follows.")` right before returning its final report.
- **Root cause (HEAD `8dfaf796`):**
  - Background `subagent` receipts return only `{"request_id": "...", "call_id": "..."}`, while `ask_agent` accepts only the final generated title (`sessions/agents/AgentRecipients.cs:41-56,65-98`), which does not exist until the async title prepass completes.
  - `SubagentSessionGuidance.cs:9` triggers unnecessary parent interrupts on minor caveats, and has no guidance against nagging active children with `ask_agent`.
- **Suggested fix:**
  - Allow addressing subagents by a stable handle returned immediately at launch (e.g., `call_id` or short session handle) in addition to final title. (Finish races cannot be eliminated entirely, but title-guessing and prepass wait failures can.)
  - Tighten `SubagentSessionGuidance.cs` to clarify: do **not** call `ask_agent` for FYIs, status notes, minor caveats, or nudging active children to hurry; include caveats in the final report unless the assumption genuinely blocks or invalidates the task.

### 15. `bash` `timeout` parameter unit trap (milliseconds passed as seconds)

- **Evidence:**
  - **28 live `bash` calls** passed `timeout: 120000` (intending 120,000 ms = 2 minutes).
  - Urd interprets `timeout` as **seconds**, turning `120000` into a **33 hour 20 minute** timeout.
  - (Also note: 1,447 of 1,455 live Bash calls ran in older sessions whose saved working directory was `/dev` rather than `/srv/dev`, which accounted for missing-repo/environment failures; that is saved session state, not a Bash tool bug.)
- **Root cause (HEAD `8dfaf796`):**
  - `BashTool.cs` accepts `timeout` in seconds with no upper bound or millisecond-confusion guard; many models default to millisecond timeouts from other tool harnesses.
- **Suggested fix:**
  - Either rename/clarify with an explicit schema hint (`timeout` in seconds, max e.g. 3600) and reject or warn on implausibly large values (e.g., `> 3600` or `>= 10000`, suggesting `"Did you pass milliseconds instead of seconds?"`).

### 16. Browser dialog rejection wording falsely claims blocked actions "wait"

- **Evidence (static code audit):**
  - `source/backend/harness/tools/browser/BrowserTool.Results.cs:59-62` (`DialogBlock`) tells the model: *"Resolve it with the dialog action; other actions on this page wait until then."*
  - `source/backend/harness/tools/browser/BrowserTool.ElementActions.cs:8-24` (`ClickAsync`, `TypeAsync`, etc.) actually returns `ResultAsync(...)` immediately when `interaction.PendingDialog is not null` without queueing or executing the requested action.
  - The tool description (`BrowserTool.cs`) repeats the same *"other actions on that page wait until the dialog action answers it"* wording.
- **Suggested fix:**
  - Update `DialogBlock` and the `browser` tool description to state clearly that actions issued while a dialog is open are **not executed** and must be retried after resolving the dialog.

### 17. Web proxy and browser results obscure failure origin and main-document vs subresource outcomes

- **Evidence:**
  - Live `web_read` had 182 failures (71 HTTP 404, 54 HTTP 403, 1 HTTP 401, 14 HTTP 5xx, 35 slot timeouts, 7 other). While most HTTP 4xx/5xx responses are external sites (e.g., YVR 403, Canadian food-inspection 500×4), 3 empty HTTP 200 reads completed cleanly and 128 large reads spilled to temp files.
  - Live `browser` had 0 hard failures in the pre-audit census, but 4 completed results contained `Failed request:` notices and 2 displayed a `"Not found"` page heading while completing cleanly.
- **Root cause (HEAD `8dfaf796`):**
  - `source/backend/harness/tools/web/browser/WebBrowserProxy.cs:125-153` can itself synthesize `502 Bad Gateway` (upstream/content-encoding), `413 Request Entity Too Large` (body-limit), and `451 Unavailable For Legal Reasons` (destination blocked), which are not clearly distinguished from origin HTTP responses in `web_read` output.
  - `source/backend/harness/tools/browser/BrowserTool.Results.cs:27-36` prepends `Failed request:` lines above the URL/snapshot without distinguishing main-document HTTP status from background subresource failures.
- **Suggested fix:**
  - Carry structured failure origin (`proxy` vs `origin` vs `slot-queue` vs `navigation-timeout`) and phase in `web_read` results.
  - Surface main-document status separately from subresource failure notices in `browser` results (without failing the tool on benign subresource aborts).

### 18. File tool variants leak generic `oldText` parameter names in error messages

- **Evidence (static code audit):**
  - `source/backend/harness/tools/file-variants/EditFileToolVariant.cs:10-32` exposes `file_path`, `old_string`, `new_string` for Claude (`Edit`) and Gemini (`replace`), translating them internally into generic `EditTool` arguments (`path`, `edits[{ oldText, newText }]`).
  - `source/backend/harness/tools/file-operations/FileEdits.cs:45-56` throws errors naming `oldText` (e.g. `"oldText was not found in the original file."`, `"oldText matches more than once..."`), and `EditTool.cs:52-53` returns `$"edit failed: {error.Message}"` verbatim through `FileToolVariant.cs:20-23`.
- **Suggested fix:**
  - Map tool/parameter names in variant error responses (or pass the active tool/parameter label into `FileEdits`) so Gemini/Claude models see `old_string` and their actual tool name rather than `edit` / `oldText`.

### 19. Static guidance and tool-description contradictions

Five concrete mismatches verified in HEAD `8dfaf796`:

1. **`PrimarySessionGuidance.cs:12-16`:** Says *"Ask questions where intent, scope or design is unclear"* and two bullets later says *"Most sessions should start with some 'grilling'. Rounds of questioning until full alignment is realized."* — conflicting guidance that encourages stalling clear requests with unnecessary rounds of questions.
2. **`SelectedSkillsContext.cs:21-23` vs `context/skills/customize-urd/SKILL.md:10-12`:** Runtime prompt instructs models to resolve *every* skill's relative paths against the skill's directory (`dirname(SKILL.md)`), while the packaged `customize-urd` skill explicitly specifies that its relative paths are relative to the Urd **source root**.
3. **`StartingResourcePruner.cs:95-129` vs `SharedPruningGuidance.cs:11`:** Pruning guidance instructs the selector never to drop uncertain candidates, but on `ContextWindowExceeded`, `SelectAsync` drops the largest instruction candidates before the selector ever sees them—and if the retry succeeds, those dropped candidates are permanently excluded.
4. **`WebReadTool.cs:14-16` / `WebReadOutput.cs:81-96` vs `SessionToolCatalog.cs:39-51`:** `web_read` spills results >8 KB to a temp file and instructs the agent to read/search that file, even when `SessionToolCatalog.Create` is constructed without file or shell tools (`environment is null || !processTools`), leaving the spill path unusable.
5. **`ListPendingCallsTool.cs:15-18` & `CancelPendingCallsTool.cs:10-12` vs `SessionToolExecution.cs:83-91,145-155`:** Descriptions refer to *"pending tool calls"* and *"all pending tool calls"*, though the registry tracks only **background** calls and excludes concurrent foreground sibling calls.

### 20. `errors.jsonl` subagent-lookup 404 storm (needs instrumentation before changing retry logic)

- **Evidence:**
  - At `2026-12-11 02:25:40 UTC`, `errors.jsonl` had **732 valid records**:
    - **430** subagent-by-call 404s (**424 occurred on Dec 10 UTC** alone)
    - 221 other 404s
    - 34 403s
    - 9 other HTTP errors
    - 35 provider failures (31 unavailable, 3 invalid response, 1 rate-limit)
    - 3 provider recovery records (WebSocket -> HTTPS fallback succeeded in 105.68s, 34.80s, and 5.13s; not additional failures)
- **Root cause hypothesis (not yet proved):**
  - `source/hosting/server/SubagentRoutes.cs:22-29` returns HTTP 404 for an absent child; `source/ui/sessions/SessionClient.ts:196-207` maps 404 to `null`; `source/ui/chat/transcript/tool-calls/useSubagentCall.ts:56-73` can retry while the transcript remains open (commit `35bd4b07` added metadata caching/revalidation but did not remove missing-link retries).
  - Because `errors.jsonl` omits sanitized parent/request/call IDs, UI retry amplification is **plausible, not proved**.
- **Suggested fix:**
  - Log sanitized parent/request/call linkage on subagent-lookup 404s (or reproduce in an owned UI test with a missing/deleted child) before changing `useSubagentCall` retry behavior.

---

## Verified Clean / Already Fixed (Do Not Chase)

- **Background completion delivery:** No lost ordinary completion was found across live or backup-only sessions (the 3 unclaimed completions out of 31 in backup-only were cancellation results on stopping runs). `SessionToolExecution.cs:169-189` and `SessionExecutionDriver.cs:181-239` persist before waking and recheck before parking.
- **Cancellation propagation:** Observed cancellations propagated cleanly to direct and nested subagents (`SubagentRuns.cs:189-212`); no orphaned subagent records were found.
- **Compaction:** All 7 recorded compactions (5 manual, 2 threshold; 0 overflow) succeeded with **85.91%–95.14%** token reduction (`1,367,127 -> 160,685` total estimated tokens, median latency 41s) and no observed state loss.
- **Caller self-ask in `list_agents`:** Fixed in `758d9beb` (marks caller `(you)` in `ListAgentsTool.cs:18-28`).
- **Silent Bash timeout wording & edit match locations:** Fixed in `48d9a3ff` and `035cc163`.
- **Provider timeouts / stream stalls:** A 352.82s gap in live run 2460 corresponded to a saved interrupt/resume receipt, and a 171.35s backup request completed normally (HEAD's 2-minute timeout in `OpenAIInferenceClient.cs:24-35` is per stream read, not total request duration). No stuck execution was established.
- **Persistent process ownership:** Observed child-launched server exited when the child finished and parent-launched server exited when the primary chat closed (consistent with ownership cleanup).
