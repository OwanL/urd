# Context

Keep four jobs separate: discover available resources, prune the starting catalog, recover an
eligible capability without rewriting history, and compact old model history. [Shortening tool output](execution.md#running-a-call)
is separate from selecting tools. Guidance describes expected behavior; tool descriptions and
schemas describe the model-visible call contract. Neither selection, saved exposure nor instruction
text grants execution authority: dispatch still checks the accepted offer and current permissions.
Original readable history stays available until [edit or final close](sessions.md#ownership-and-retention).

## SessionContextManager

A primary or subagent execution owns one `SessionContextManager`. When the current snapshot
matches the compaction boundary, it needs no further snapshot read. Otherwise it restores
the saved snapshot for that boundary, rebinding compatible tools, or plans a fresh snapshot.
A cold resume without a saved snapshot rebuilds without rerunning title or pruning tools.
SQLite owns durable history. Reconstruct messages from the records captured for each request;
do not keep a second mutable copy of that history.

Each [session type](sessions.md#session-core) uses its own manager and history; it does not share
the parent's conversation or capabilities. Title and pruning use `SessionLoop` with focused prompts,
limited tools and separate conversations. They may run concurrently with one another and the main
request; turns within each auxiliary conversation are sequential. Neither launches nested prepasses.
Summary generation is a separate one-shot operation without tools or workspace discovery.

Keep the existing division of labour. `StartingContextBuilder` constructs a snapshot;
`StartingContextStorage` reads and activates it. Activation stays in the transaction that starts
the request. The manager coordinates these operations rather than implementing discovery,
pruning, storage or summarisation itself. This does not change where system prompts are authored.

## Starting context

`InstructionResourceDiscovery` finds and loads instructions and skill metadata;
`StartingResourcePruner` selects from supplied candidates; `StartingContextBuilder` handles
protection and composition. It explicitly emits `SharedAgentGuidance`, the applicable
`PrimarySessionGuidance` or `SubagentSessionGuidance`, scoped instruction documents, selected skill
metadata (`SelectedSkillsContext`), then runtime environment context ending with the snapshot
timestamp. Existing saved snapshots keep their original order. Fixed guidance, including built-in
working defaults, bypasses selection; no generic contribution registration or reflection. Keep
authored guidance separate from user/project resources.

- **Scope:** working directory and descendants, without requiring Git; do not import
  ancestor/sibling workspace instructions. Recognize the bounded agent-facing Markdown filename set
  (`AGENTS.md`, append-system and instruction-name variants), not ordinary docs or other harness
  configuration folders. `CLAUDE.md` and `GEMINI.md` are recognized filename groups ignored by
  default. Apply current ignore/include rules and safety checks even to protected files. Order
  selected documents by scope depth and path. Skills are `SKILL.md` metadata (name, description and
  path) from the project and packaged directory. Their bodies are read on demand, with referenced
  paths relative to the skill directory unless the skill specifies another base. A selected project
  skill can shadow an unprotected packaged skill of the same name; protection uses stable paths,
  not display names.
- **Linked directories:** normalize an explicit working directory lexically (including `..`), then
  resolve links in that path once so tools and discovery use the same directory. Reject a selection
  that would leave behind an ignore, include or protection rule on the requested path. Rules remain
  path-based: use the resolved spelling for later rules, not another alias of the same directory.
  Existing defaults and chats are not rewritten. Preparation retries compare the original request,
  not the current link target. Discovery still rejects links in the project and revalidates opened files.
- **Index:** a shared path-only SQLite catalog beside the session DB
  (`<DataRoot>/urd.sqlite.instructions.sqlite`) survives restart. Serve last-known paths while
  single-flight reconciliation works in the background; watch active roots incrementally. If
  coverage is lost, re-reconcile. A completed scan without watcher coverage is not live coverage;
  reconcile again on later requests.
  Cancelling one caller does not cancel shared scans. The bundled `fd` is resolved from the backend
  layout, not `PATH`; unknown/remote mount traversal fails closed. Revalidate opened resources. If
  the index misses an explicitly protected path, check that path directly under the same scope,
  ignore, mount, link and opened-file rules; do not wait for a partial scan or search for other
  missing optional files.
- **Snapshot:** activate the exact ordered instruction/tool snapshot for the initial or
  committed-compaction boundary atomically with
  [attempt recording](execution.md#send-attempt-and-result-recording). Do not publish a partly
  selected snapshot. Planning compaction reads the active context without discovery/selection.
  Ordinary continuation and reopening reuse the snapshot. Stored exposure does not authorize
  incompatible or disabled tools. On restore, recognize the exact previous declarations for
  `list_pending_calls`, `cancel_pending_calls` and `web_read` without requiring compaction.
  Refresh their descriptions of background behaviour, scope and optional paging. Do not rewrite
  the saved boundary or calls.

## Pruning

Retain AI-based pruning with protected resources. Discovery is not a replacement. Run
independent parallel conversations for tools, skills and additional instructions through one
`StartingResourcePruner`. Each receives its own candidate list and task brief, can optionally
explore through `read` / `bash`, and cannot use siblings' findings, main history or run-wide control
tools. Treat candidate text as data. Do not add pruning-specific time, token, turn or tool budgets;
normal permissions, limits and owned cleanup apply. Bash is not technically read-only. Favor
retaining useful capabilities over aggressive guesses.

| Boundary | Selector task input |
| --- | --- |
| First prompt in a fresh session | User prompt (the task for a child) |
| First automatic continuation after successful compaction | Compaction summary only |
| First manual continuation after successful compaction | Summary followed by the new user message |

Omit retained continuation context from post-compaction selection, not from the main request. No
selectors start just because compaction completes. Failed/cancelled compaction, ordinary messages,
reopen, model/settings changes, resource edits or recovery do not independently trigger selection.
No standalone manual re-prune.

- **Protection:** exclude protected resources (including IDs and text) before building selector
  inputs, then retain applicable protections when merging. File protection is not secrecy and does
  not override discovery constraints. All tools available to the session, including `browser` when
  configured, are protected by default. A saved list, even an empty one, replaces that default.
  Running background tools receive separate runtime protection at post-compaction preparation.
  Settings source preview/protection uses shared discovery for the default working directory;
  session preparation applies rules to its actual directory.
- **Payload:** file candidates are grouped by directory with opaque per-file IDs. The manifest keeps
  mandatory metadata, paths and IDs, while optional serialized text/references have a 16 KiB budget
  per selector, with a 2 KiB per-string limit. References identify only identical text fields, not
  interchangeable files; omitted text is not evidence of irrelevance. Keep selected original
  resources, not rewritten definitions. Ignore unknown and duplicate IDs, preserving stable order.
  Skill bodies remain on demand.
- **Children:** initially inherit the parent's active tool capabilities and instruction paths, then
  keep their own previous selections after their own compaction. Reapply identities to fresh
  discovery/catalog and current protections; drop missing entries and use current file text. A
  missing inheritable category prunes normally. At each fresh boundary, Small and Medium children
  get all eligible skill names, descriptions and paths without a skill selector, including on cold
  recovery. Large children select skills separately. Skipped categories have no pruning row.
- **Models and fallback:** each primary prepass purpose defaults to the configured Small bucket,
  with a separate saved bucket/exact-model choice. Children use their assigned bucket under the
  primary's live provider policy. Skip unavailable choices with a warning, never substitute the main
  model. Ordinary failed tool selection keeps all tools; failed skill or instruction selection keeps
  only protected resources. Successful siblings still apply. On instruction overflow, first retry
  without optional text/references; if it still overflows, split candidates sequentially in halves
  while preserving original IDs. Validate each answer only against submitted IDs and combine
  selections in original order. A single entry that still overflows triggers the protected-only
  fallback with a clear warning; successful selection never hides dropped candidates. Cancellation
  does not start the main request; a save/cleanup fault fences it rather than falling back. Keep
  per-category outcomes inspectable and distinguish a fallback from successful selection.

## First-message title

The primary or subagent session selects the title prompt. `SessionExecution` claims the
attempt and starts generation before pruning. It owns cancellation and joins the work.
`SessionContextManager` never triggers a title. Rebuilding context cannot start another attempt.
`TitleGenerator` supplies validation, correction and fallback rules. The
[shared loop](sessions.md#session-loop) applies validation to final answers, not tool turns.

Run once alongside initial pruning, using only the first prompt/task and optional independent `read` / `bash` exploration. Choose the model
separately using the prepass rules. Commit
the attempt before contact; no re-generation on subsequent messages, compaction or reopen.
A primary named with `urd sessions rename` before the claim skips generation. A rename during
generation waits outside the session lock for that attempt, then saves the manual title without
an owning execution. Once pruning settles, title work does not delay main requests/output; it publishes
via guarded metadata and remains cancellable/joined before settlement.

Ask for two or three descriptive words targeting 20 characters including spaces. Keep the
**30 Unicode scalar** limit internal. Accept a valid title up to that limit and allow one
correction otherwise. If the corrected title is only too long, keep the longest prefix of whole
words that fits, cutting at 30 scalars only if no word fits. On failure or cancellation, use the
normalized, truncated first prompt/task, leaving the placeholder only if no text remains. Keep
the lowest free ` (n)` collision suffix within the cap. `new session` and `generating title`
placeholders (including their numbered forms) are not communication addresses. Subagent titles
remain immutable. See
[agent communication](sessions.md#agent-communication).

## Dynamic tool discovery

The exposure policy is selected; native append and wrapper routes still need qualification. Keep the
already-sent model-visible prefix stable in ordinary continuation, not just the database rows:
instruction text, tool definition/order, serialized native items and result projection all matter.
Cache eligibility is not a cache-hit or cost guarantee. Appending an on-demand skill body preserves
the preceding prefix; rewriting prior metadata or a delivered body does not.

Use provider-native appended definitions only when **both provider and adapter** are qualified; omit
the wrapper from that initial catalog. Otherwise advertise a stable invocation wrapper from the
start and append eligible recovered-tool descriptions to context. Initial/protected tools need not
all be wrapped. Ordinary tools-list mutation is not the selected fallback. Do not insert a late
wrapper, silently switch route on rejection, or rerun selection/replay tools to repair history.

Both routes use [one permission-checked dispatch path](execution.md#tool-dispatch). Restore the
stable source/definition identity, exact ordered disclosure and native items as needed, original
call ID/name/arguments, resolved target (for wrappers), and exact matching model-visible results.
Rebuild live bindings separately; deny stale, revoked or incompatible definitions instead of
silently rebinding. Recovered capabilities that must survive compaction cannot depend on prose
summaries remembering them.

An explicit idle model/provider switch may lose nonportable private reasoning without blocking for
confirmation. Do not silently lose visible text, results or attachments, replay tools, expand
billing scope or substitute another provider automatically. Reuse eligible selected capabilities
without rescoring. Edits/compaction are explicit context boundaries. Ordinary resource edits do not
rewrite history; simple deliberate reload is a candidate, not a required control or live-reload
subsystem. Exact reload/switch/reset handling and visible-content incompatibility remain open.

**Qualification:** Responses `additional_tools` preserved ordered native items in scripted adapter
and SQLite-envelope tests with explicit native capture/reconstruction; not production session-row,
process-kill or live plan-route acceptance. ChatGPT-plan `tool_search` is distinct and not
supported. Standard Anthropic `IChatClient` projection did not preserve beta inline tool blocks;
qualify a native adapter before use. No Ollama adapter native append or durable native call identity
was established; tool calling must work before a wrapper can help. Qualify actual model wrapper
reliability, discovery triggers and definition lifecycle, revocation/concurrent changes, provider
serialization, full reload/recovery and real cache reuse. See [providers](../features/providers.md)
and [prompt-cache accounting](../features/usage.md).

## History compaction

`SessionContextManager` prepares the compaction plan and rereads committed history to update
the request's context stamp. Planning alone does not activate a snapshot. `SessionExecution`
chooses the summary model and coordinates the guarded save. `HistoryCompactor` chooses a safe
cut, requests a summary and checks that the proposed replacement reduces context size.
Keep summary generation a standalone, one-shot operation under the parent execution. It uses
shared provider handling and diagnostics without entering `SessionLoop`, offering tools,
pruning starting context or triggering another compaction.
The parent keeps its existing history until the replacement passes the checks and is committed.
The following behaviour must be preserved.

Summarize older model context without removing the user's transcript. Manual, threshold and
classified overflow compaction use the allowed Small bucket, filtered by the primary's provider
choice. May try another eligible assignment after an unavailable connection/grant rejects before
output, and fall back to the conversation model only after eligible Small choices are exhausted and
its provider is permitted. Use the summary selection's reasoning effort and route rules. Do not
switch on ambiguous failures or after output. If no candidate is available, threshold processing
sends the original context; manual and overflow attempts report failure. A classified context-window
rejection allows one compact-and-retry only before any output (including buffered output) or tool
calls. Generic HTTP failures, unsafe cuts and failed summaries do not authorize retry. Never replay
a tool.

- **Budget and cut:** use the current preference at each check. Default trigger 150,000 tokens even
  with unknown context window; an explicit count replaces it. For known windows, cap the trigger at
  the window less one fifth of its size, with headroom capped at 16,384 tokens. Unknown windows do
  not block Send. Compact when usage exceeds the effective trigger. Aim to retain the smaller of
  20,000 tokens and half that trigger; prefer whole turns, then safe assistant continuations. Keep
  an oversized latest turn if necessary, never split a call/result pair, and do not cut if no safe
  boundary exists.
- **Summary:** describe the task and standing constraints at the cut, decisions and reversals with
  their reasons and verification limits, and what remains open. Merge any previous summary with the
  newly removed history, retiring resolved blockers and superseded details. Keep references needed
  to resume rather than cumulative file lists. Distinguish human answers (including `ask_user`)
  from agent and tool messages even when they share the user role. Match background results by
  session-local label; a missing reply does not establish that a call is still running. Omit native
  payloads/reasoning, bound tool text and distinguish quoted data from instructions. Cap output at
  8,192 tokens or a quarter of the known window (whichever is smaller, subject to the minimum
  budget). ChatGPT cannot accept the output-cap parameter; local completion/size (32,768 characters)
  and context-reduction checks still apply. Where usage is missing, text estimate is heuristic.
  Rebuild the background appendix from storage using each session-local label (e.g. `bash#2`)
  and full arguments for running calls, undelivered completions and calls with completions in retained
  history. It counts toward estimated context, not generated-summary output. Re-present the current
  agent question.
- **Commit:** save summary and metadata-only transcript marker together under the current history
  revision. A no-op, failed, cancelled or stale attempt does not advance the boundary. Compaction
  completion does not itself start pruning. A manual request while busy can queue one in-memory
  compaction, starting after execution cleanup and any waking question run; no replay on reopen.
  Its ID is reserved across sessions while the in-memory receipt is readable. Fencing or a
  revision change invalidates the work. Interrupt preserves a separately queued compaction;
  terminal Stop on a saved tree without a live owner invalidates it.
- **Concurrent input:** Send during automatic compaction uses ordinary steering. During manual
  compaction, the first accepted prompt reserves one conversation execution with its own model and
  reasoning settings, without changing the compaction. Later prompts use that reserved selection,
  up to eight pending deliveries. Receipts and queue commit together, and compaction settlement
  activates the reserved run before other admission. A no-op or failure still starts the queued run
  with the last usable context. Interrupt or normal shutdown preserves the queued prompts with
  the paused compaction. Terminal Stop retires them as not sent. No queued prompt is sent
  automatically on reopen. See [session HTTP](../development/server.md#session-http-contract).

### Context meter

The snapshot distinguishes `measured`, `estimated` and `lastMeasured` context usage. For recognized
text models, reuse a compatible completed request's reported input + output and tokenize only newer
material, including results of calls from that request. Without a compatible checkpoint estimate the
full prompt. History edits, compaction, Continue omission and incompatible models can invalidate it.
Sample large text and bound JSON work; count observable output in batches, including Responses
argument deltas, outside the session lock. Images or unsupported representations may leave a last
measurement. Framing, encrypted reasoning and changing declarations are not counted exactly.

Estimates are attempt-local and in memory, published via notices without polling or per-chunk DB
writes. Mark them `~` in the browser. A committed terminal count supersedes an estimate; a
compatible prior count may remain during preparation or after Stop without usage. Estimates do not
drive compaction or change [provider usage/accounting](../features/usage.md). Live accuracy is
unqualified by synthetic streams.

## Pruning evidence and remaining work

The [sanitized classification CSV](pruning-classification-summary.csv) preserves strategy, stage
and domain results not repeated here. Stages and scopes overlap; their run counts are not independent
trials and must not be summed. The 18-task fixed-guidance comparison measured labelled relevance and
preparation latency, not task success or provider-token savings. Conservative parallel selection kept
required groups but retained only 55.7% of optional useful entries (34.3% for skills). At a 5:1
useful-loss penalty, keep-all had lower observed loss, though the difference was uncertain. Larger
penalties favored keep-all; uncalibrated confidence thresholds did not remove harmful losses. Whole-
guidance trials failed the required-instruction gate. This evidence does not change the selected
policy or qualify instruction retention with live exploration.

Keep current file-pruning defaults; do not enable heading previews on inconclusive replays. Open
verification is whether grouped skill catalogs outperform flat catalogs with the same read access,
fresh tasks and independent labels, and whether any selection improvement survives follow-up context
and end-to-end latency. Score required workspace rules, helpful optional rules and out-of-scope copies
separately. Compare protection of always-applicable rules with inference without pinning every nested
instruction file. Repeated catalogs are a cache opportunity, not permission to reuse another task's
selection. A limited synthetic lookup is not evidence of stable relevance or cost savings. Published
scanner layout and end-to-end discovery still need cross-platform qualification. See
[testing](../development/testing.md) for deterministic checks, not live quality approval.
