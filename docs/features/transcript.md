# Transcript

The loading and retention sections below describe the current implementation being replaced.
See the [transcript architecture](../architecture/transcript.md) for the agreed replacement.

The transcript is the readable, linear history of a session. Original source and durable
execution facts are authoritative; formatting structures and viewport caches are disposable.
See [sessions](../architecture/sessions.md), [execution](../architecture/execution.md)
and [UI development](../development/ui.md) for adjacent ownership. Schema 36 is the
durable-data baseline: supported upgrades run on startup, preserve recoverability on
failure and never reset data. Browser-persisted UI state is separately versioned and
incompatible state is discarded rather than migrated.

## Transcript preview

The legacy Markdown workspace remains the default. Add `?transcript=simple` to try the opt-in
v4 transcript pilot. It formats whole messages on the server and streams bounded, independently
renderable Markdown blocks over v4 watches. Very large replies may take longer to format; they
do not switch to plain text. A tab switch keeps the displayed chat, its selected tab and composer
aligned until the new viewport is ready. Send during the wait still goes to the displayed chat.

The earlier v3 projected preview has been removed. `?transcript=projected` now falls back to
the legacy default; reload tabs still running the old projected client. The pilot uses the same
durable history and a separate disposable render cache; reading position is local to the browser tab. Quantitative
qualification remains incomplete. Neither the pilot nor removal of v3 is acceptance of v4 or
approval to replace the legacy default.

### Simplified desktop pilot

On a synthetic 24,000-entry transcript, the v4 pilot reached both visible markers in all
120 cold trials. These are loopback measurements on Windows with a 1280×800 headless
Chromium viewport (656 px for the transcript), 20 trials per cell. The interval is from
the tab click to the first frame sample with both markers visible. Browser CPU throttling
does not throttle the server. Startup, page navigation and first-ever huge formatting
are separate.

| Browser CPU / derived cache | Baseline p95 (ms) | Pilot p50 / p95 / max (ms) | Pilot trials with a task over 50 ms |
| --- | ---: | ---: | ---: |
| 1× / valid disk | 86.9 | 56.3 / 57.7 / 71.9 | 0/20 |
| 1× / ordinary miss | 147.4 | 71.6 / 73.7 / 76.6 | 0/20 |
| 4× / valid disk | 362.3 | 155.3 / 176.0 / 177.2 | 0/20 |
| 4× / ordinary miss | 413.6 | 176.3 / 215.2 / 221.9 | 0/20 |
| 6× / valid disk | 487.2 | 219.6 / 244.4 / 254.9 | 15/20 |
| 6× / ordinary miss | 395.7 | 269.4 / 316.9 / 335.3 | 13/20 |

The baseline ran under higher ambient CPU load, so the difference is not a controlled
speedup estimate. Only 1× met the 100 ms cold p95 target. A separate 6× trace attributed
64–82 ms tasks to viewport growth, promotion and reveal. While following, commit-to-visible
upper-bound p95 was 25.4, 40.4 and 61.7 ms at 1×, 4× and 6× (30 correlated markers at each
rate). The cold and rendering gates remain unmet. This desktop run does not qualify a
phone or the layer-specific memory budgets.

In separate navigation probes at 1×, 4× and 6×, indexed Jump to latest took 60.7, 115.6
and 172.6 ms p95. Return to a chat whose transcript DOM was absent took 31.5, 69.4 and
160.8 ms p95 (20 trials per condition and rate). Server and disk caches could already
be warm. In that pilot's wire check the returning watch advertised no block versions and
the snapshot sent 24 full block bodies. Those measurements predate the reuse update below.

### Retained block reuse update

The current opt-in can reveal a retained viewport at the saved position while its fresh watch
reconciles. It shows last-known content, not current session facts. The draft remains editable;
Send waits for current control facts on the returning chat. A held switch still allows sending
from the displayed chat. The focused Chromium checks verified both behaviors.

On the same synthetic transcript and loopback viewport, a new Release run recovered both cold
markers in all 120 trials (20 per cell). Only the 1× valid-disk cell passed the 100 ms p95 target.
The misses above 100 ms at 1× were not attributed; no task over 50 ms was observed in those trials.

| Browser CPU / derived cache | Cold p50 / p95 / max (ms) | Longest observed task over 50 ms |
| --- | ---: | ---: |
| 1× / valid disk | 56.7 / 88.4 / 89.1 | None |
| 1× / ordinary miss | 72.3 / 137.4 / 163.3 | None |
| 4× / valid disk | 151.5 / 173.7 / 182.9 | None |
| 4× / ordinary miss | 175.0 / 186.2 / 190.1 | None |
| 6× / valid disk | 264.4 / 289.8 / 293.9 | 68 ms |
| 6× / ordinary miss | 301.2 / 331.9 / 336.6 | 69 ms |

Warm return to a saved marker took p50/p95 of 13.1/14.8 ms at 1×, 75.8/89.3 ms at 4× and
156.0/206.1 ms at 6× (20 per rate). The longest observed warm task was 78 ms at 6×. These are
times to visible content in the selected tab, not current Send readiness. In a separate held-watch
check the saved marker appeared before reconciliation at every rate, so waiting for the fresh
watch cannot explain that check's slower throttled reveals.

All nine audited warm watches used 24 exact references and sent no unchanged bodies or retries.
The uncompressed SSE event was 28,653 bytes instead of 46,038 bytes on first open; the returning
watch also sent 4,557 bytes of JSON. This verifies reuse in the exercised wire case. It does not
qualify the 33 ms return target, resident memory, or a physical phone.

## Current composition

The normal application mounts the Markdown workspace and composes the backend Markdown
service. It uses bounded message windows and indexed whole-history navigation, source
anchors, selected-span retention and local reading intent. Inactive tabs can evict content;
focus or selection can retain additional panels. Reads and formatting leases are scoped to
the page and reclaimed on disconnect or shutdown, including late opens. Reconnect and
reflow preserve source-based reading positions. Visible streaming messages coalesce
intermediate formatting; the latest consistent formatted view remains readable while a
new one is pending. These limits bound specific accounted resources, not process memory or
transient parse cost.

A completed run with tool work before its final answer has an inline **Worked for …**
button. It starts closed; opening it shows the original transcript rows in order, above
that answer. Long work uses the conversation scrollbar. The button remains reachable
while scrolling through the work. Hovering the button or a folded-work tool icon does
not open details; click or use Enter/Space to inspect. Choices last for this page,
including switching away from and back to a chat. The label is **Finished work** if
no reliable duration was recorded. Active runs, failed or cancelled runs, and answers
without tool work do not acquire a disclosure.

A historical normal-startup check used isolated data and exercised formatted streaming,
selection, tab return, reload and resize. Earlier synthetic and frozen Workspace probes
covered indexed 100k-entry seeks, source restoration and retained-tab reflow. They are
not current-schema acceptance, retained browser regression coverage, native lifecycle
qualification or proof of memory recovery. See [testing](../development/testing.md).

## Reading and navigation requirements

- Render user and assistant Markdown continuously, including large replies, code and
  tables. The selected table dialect is standard GFM: an unescaped pipe inside a code
  span still delimits a table cell; escaped pipes remain content. Transport pages are not
  independent Markdown documents: references, fences, lists and other syntax can cross
  page boundaries or change with later input.
- Virtualize within large items as well as between entries. The scrollbar represents the
  whole retained conversation and supports distant jumps without fetching every intervening
  body. Estimate offscreen geometry and correct it without moving the visible source anchor.
  Future prompt markers should share this position model and resolve the actual prompt;
  markers are desired direction, not an immediate delivery claim.
- Preserve reading position, follow intent, focus and drafts across updates and reload.
  Small local navigation state may persist; content need not. Native selection uses
  temporary selected-span retention until selection clears, including between rows and
  within large messages. Do not invent a selection cap or a custom selection engine
  without demonstrated need; selection can temporarily increase memory.
- Keep execution, input and scrolling responsive while formatting falls behind. Show the
  last consistent formatted generation and catch up; do not flash raw Markdown or divert
  large replies to a separate plain-text reader. Parsing belongs outside execution/storage
  critical sections; share and bound scheduling and release derived structures when idle.
- Full-history search is deferred. Native Find can cover only rendered content. Math and
  diagrams are deferred; preserve compatible extension points without eagerly loading them
  or building a general plugin framework.

## Order, streaming and details

Entries follow provider-observed order: text runs, tool calls and reasoning must not be
regrouped into all text then all calls. Where a provider cannot expose ordering, do not
fabricate it. Pending user input is separate from conversation history until Urd starts
sending a request containing it. A subsequent request failure leaves it in the conversation
with the failure, not automatically back in the queue; dispatch does not prove the model
consumed it. When a transient provider failure is retried, Urd retracts the attempt's
provisional assistant output without deleting the input or earlier completed turns. The
replacement streams under fresh message identities within the same history revision.
Pending cancellation/recovery presentation and the exact observable promotion boundary
still need care without weakening durable input receipts.

Provider-supplied partial tool arguments can appear as provisional `tool-draft` updates
before execution. They are not durable calls, may be incomplete JSON and do not authorize
execution. Validated reservation promotes a matching draft; failure, stop or retry discards
it. Providers without incremental input do not get invented streaming. Unfinished drafts
can be lost on backend crash. Core running-tool progress is transient and bounded; it is not
forwarded to the browser, and shell output is reported on completion. Completed inspection
reflects the model-facing result, not raw process I/O. UI availability does not
prove the model consumed it. The producer/pruner owns reduction, omission and recall;
transcript display must not independently prune, invent notices or retain a second raw log.
Load details on demand and release their resources when closed. Tool inspection previews
stop reading when they know there is more to show. A truncated field has no token estimate.
Use **Show more** to load the full input and model-facing output, or **Copy** to copy it. See the
[tool transcript API](../development/server.md#session-http-contract).

Reasoning summaries are intended as durable, readable entries, with unknown or unsummarized
reasoning inspectable rather than misclassified by model name. Opaque provider continuation
is private, not transcript text. Typed reasoning/tool detail and provider capability
qualification remain separate work; these requirements do not imply all are delivered.
Subagent rows show the title, model, elapsed time and cost without embedding the child transcript
in the parent. The title opens the child; completed reports are available on demand from the
elapsed-time control. A compaction marker makes the supplied summary inspectable
while earlier original entries remain readable. Editing an earlier prompt permanently
discards subsequent entries; discarded anchors fall back to the edited prompt, with no
promised undo or prior-version archive.

## Images and attachments

External Markdown images remain external, not managed copies. Automatic lazy loading near
the viewport is approved as a separate fast-follow after core qualification; it contacts
the image host and is not permission to fetch all history. Pasted user images are supported in drafts and inline edits, with uploads and model capability
checks before Send; see [UI development](../development/ui.md). Tool-returned images are
on-demand, not decoded full-size in collapsed rows.

The assistant local-image slice captures complete Markdown image nodes from assistant text,
resolving local relative paths against the session working directory. It does not resolve
bare links, code, user messages, tool output, network shares or URLs. Capture is asynchronous
and does not block text; failed imports retain alt-text fallback and reopening must not reread
the original mutable path. Managed bytes are served privately, scoped to the owning message.
Local assistant-image capture is separate from user uploads, external-image fetching and
provider image delivery.

Managed bytes must be independent of mutable paths. Publish complete bytes before acknowledging
a reference; commit the reference with its owner. Failed commits must not delete shared or
pre-existing files. Missing bytes remain explicitly unavailable, never silently substituted or
recreated by rerunning a producer. Cleanup must coordinate references, publication and active
readers; a zero-reference query alone is not a lease. General attachment cleanup mechanics
remain open. For pasted/uploaded images, the owner chose to retain only the version sent to
the model, with Urd responsible for any downscaling. Broader attachment requirements do not
imply support for arbitrary file uploads.

An adaptive oversized result/reference view is a proposal, not a delivered design. Before
integration it needs a disposable prototype against complete raw/file content, including
fidelity, navigation, explicit reference expansion, unavailable fallback, responsiveness and
resource release. Never dereference arbitrary path-like text or imply a referenced file was
sent to the model.

## Loading and retaining readable rows

- Position reads no longer wait for a scroll pause. The first uncovered location can start a
  read immediately. While one is in flight, movement updates the desired location instead of
  cancelling and restarting the request. Adjacent reads start before the viewport reaches the
  metadata edge. Results that miss the new location do not replace the displayed window.
- An ordinary short message needs one Markdown open to get its first readable content. The
  server resolves one exact text entry at the requested history revision. When opening at the
  default tail it can return the location and first bounded page together. Larger windows,
  saved source anchors and replacements can still require separate reads.
- Committed extensions to an existing open reply carry its absolute cursor and layout weight.
  They do not invalidate the question list or trigger a full snapshot/window read. Structural
  changes (including first and final output), a changed question list, edits and reconnects
  still reconcile. A reader in an older window keeps their anchor; its scrollbar total catches
  up on the next seek or structural refresh instead of moving that reader per chunk.
- Message bodies and pasted images warm in the direction of travel and remain available a
  little farther behind the viewport. Visible gaps in a long message take priority over
  prefetch. Hidden panels do not start speculative work. The page normally admits up to 24
  formatted bodies (four initial reads at once) and 4 MiB of estimated formatted content.
  Visible or pinned content can exceed those soft budgets; a 30-body ceiling leaves room for
  overlapping old/new leases during handoff. Pasted images have separate limits: eight
  retained, two loads at a time and 48 MiB estimated from decoded dimensions. These are
  admission and retention controls, **not** limits on DOM, JS heap, decoded browser resources
  or process memory. Selection can pin additional pieces inside retained views.

### What changed in the synthetic checks

The checks below used isolated profiles, loopback responses and headless Chromium. They
measure this fixture, not production latency or a process-memory budget.

| Check | Post-fix observation |
| --- | --- |
| Scroll across 2,400 rows for 30 frames | The first position request started in 16–19 ms. Six or seven reads started during movement, rather than none. All twelve trials settled with rows at the target. At roughly 57 rows/frame, 29–30 samples were still blank; a 60-row window cannot stay ahead at that speed. At roughly six rows/frame, 1–2 samples were blank with instant metadata and 21–23 with 50 ms reads. |
| Switch back to the populated chat | Two retained returns in the final loopback run took 29 and 55 ms to show the marker, with **no Markdown opens or releases**. The two evicted returns took 111 and 129 ms and made 19–20 API requests (56–57 in the control). Other tab state still refreshes on return. |
| Stream 40 chunks into the following chat | The final loopback run made **217 requests, versus 332 in the control**. Snapshot reads fell from 33 to 5, position-window reads from 32 to 4, and question reads from 33 to 0. Formatting was still substantial: 38 Markdown opens and 79 piece reads. The final marker rendered; in a separate 460-row table reply the final cell intersected the viewport after settlement. Neither check measures commit-to-paint latency. |
| Evict and return twice | From the empty start to the end of both cycles, Chromium's working set rose from 269 to 390 MiB, the backend's from 129 to 144 MiB, and page JS heap after diagnostic GC from 3.3 to 4.9 MiB. Chromium also rose by about 120 MiB in the control. Eviction did **not** imply an immediate drop in resident memory. |

## Scroll, fetch and memory baseline (2026-11-30)

This section records the **pre-fix** implementation and measurements from the original audit, not current qualification.

**Finding:** the bounded history is worth keeping. Two different scheduling decisions can leave
readers looking at empty space: position reads wait for scrolling to stop, and formatted bodies
are discarded close to the viewport and must be fetched again. A larger server cache alone
would fix neither.

### Baseline fetch and retention behavior

- On normal startup, open tabs receive lightweight status events. The active primary chat waits
  for a watch notice, reads a snapshot, then uses its history revision to locate an indexed
  position window (up to 60 entry descriptors, not message bodies) at the tail or saved anchor.
  Subsequent change notices refresh the active view.
  Scrolling within covered metadata needs no new position read. See
  [Chat](../../source/ui/chat/Chat.tsx) and [position reads](../../source/ui/chat/transcript/reading/usePositionWindow.ts).
- Row shells extend one viewport above and below the screen. A text body starts closer in, at
  160 px. Its ordinary first formatted text requires **open → locate → pieces**, sequentially;
  larger windows can need more pages or context. Source-anchor mapping and lease release are
  separate requests. Application API reads use `no-store`; a hit in the server's derived Markdown
  cache skips parsing, **not** the browser round trips. Without a saved cursor, the first page is
  near the message end; a gap *inside* a long reply triggers a read only once visible. See
  [RichMessageBody](../../source/ui/chat/transcript/RichMessageBody.tsx) and
  [initial window preparation](../../source/ui/markdown-rendering/windowing/MarkdownWindowPreparation.ts).
- Crossing back outside that same 160 px margin normally releases the formatted body. Its host
  can preserve height, not readable text. Three recent chats, including the active one, normally
  retain their views. Paused Markdown can keep its DOM and lease; focus, selection and uploads
  can retain additional panels. The 256-piece target is per message window, not a tab-wide byte
  ceiling. Only navigation state, not a durable body cache, is needed for restoration.
- Ordinary tool rows use labels; inspection requests a preview, not full output. Agent exchanges
  also fetch a preview to show the conversation inline. A bounded preview does not bound all
  server work: [ToolTranscriptPreview](../../source/backend/harness/storage/tools/ToolTranscriptPreview.cs)
  still reads through the input and model-facing output text to determine its length. Pasted user
  images reserve their aspect ratio but start fetching only on intersection; leaving view or
  pausing revokes the URL. Managed assistant images begin within 160 px and decode before
  replacing alt text. External Markdown URLs are not automatically fetched by this renderer.
- The server shares identical Markdown generations. Its limits are **64 entries, 384 MiB of
  accounted retention, 32 pending keys and 64 leases** across clients, not preallocation or a
  process memory cap. A miss assembles the whole message before parsing; transient strings, parse
  trees and unpublished indexes on the two workers are outside that budget. Even a hit first
  reconstructs a position window of up to 60 descriptors to validate *one* message. See
  [open](../../source/backend/markdown-rendering/MessageMarkdownService.cs),
  [position lookup](../../source/backend/harness/storage/transcript/TranscriptPositionReader.cs)
  and [configured limits](../../source/hosting/server/Program.cs).

### Measured behavior

Two browser probes used the checkout's real rendering code in headless Chromium and synthetic
sources. Times are DOM/layout observations sampled at animation frames, not pixel timestamps.

| Action | Result |
| --- | --- |
| Seek through 2,400 fixed-weight rows, instant 60-row position pages, immediate text bodies | One distant jump took 105 ms to show an intersecting row. Moving the position every frame for 30 frames produced **no intersecting row in all 30 samples** and **no new position request during movement**. Rows returned 104–117 ms after the last move (three runs; 587–600 ms empty in total). The 75 ms trailing debounce is on the critical path even without network or parsing. |
| Scroll an evicted one-line prompt into a 300 px viewport, five trials per condition | With 20 ms injected at each of open, locate and first piece, 20 px/frame showed no blank frames; 100 px/frame showed **three** (~50 ms); jumping straight into view showed **five** (~83 ms). With no delay the jump still showed two blank frames. Five reversals that stayed within the warm margin needed no reopen and had no blank samples. |

A separate loopback trial used the production UI bundle from the original audit snapshot, the pre-existing
16:35 Release backend (not rebuilt at that revision), a fresh `ServerProcess` profile and
`LocalModelServer`. One chat held 15 short prompt/reply pairs with Markdown paragraphs; three
other chats were empty. No live accounts, user transcripts or obsolete database seed were used.
Timing was from a tab click to the first animation-frame sample with the final reply's row
intersecting the viewport and its final marker in the DOM. This measures *time to the wanted
reply*, not how long the entire screen was blank. Request counts include 650 ms of drain.

| Action | Observed in three complete tab-cycle trials, each with a fresh profile |
| --- | --- |
| First visit to populated chat | **447, 548 and 980 ms; 56 API requests**. Twelve lease opens, twelve locates and twelve piece reads; seven leases released during settling. One captured position response was 32,646 encoded body bytes. |
| Return while retained | **28–50 ms**, but 11–33 API requests: two returns reused the bodies, another reopened five. Retention helped first readability; it did not guarantee a network-free return. |
| Return after three other chats evicted it | **199–302 ms; 57–58 API requests**, including twelve opens. The backend had already served the same content. |

Streaming was also request-heavy. The loopback model sent 4,000 ASCII bytes in 40 chunks, 100 ms
apart, with no user questions. In three runs that displayed the last marker, the browser started
**358–376 API requests in 4.9–5.1 s**, including the 650 ms drain. There were 34–36 reads apiece
of snapshot, position window and pending questions. The rest included Markdown opens, pages,
source-anchor lookups and releases. The [question panel](../../source/ui/chat/ask-user/UserQuestions.tsx)
refreshes on the general session notice, even when only output changed. In two other runs the
last marker was not observed within 10–12 s. A follow-up saw a completed run but only the prefix
through paragraph 29 in the DOM. That is not evidence of lost content: follow position and
virtualized page boundaries were not established in those two runs. Commit-to-paint latency
remains unqualified.

Memory samples below cover the **whole application in this fixture**, not the cost of a message.
Windows working sets sum the processes in each owned tree (four browser, two backend; shared
pages can count twice). The JS column is page heap after explicit diagnostic GC, not total
renderer memory. Working sets were sampled before that phase's GC.

| State | Chromium working set | Backend working set | Page JS heap |
| --- | ---: | ---: | ---: |
| Empty chat active, history already seeded | 238–240 MiB | 128–135 MiB | 3.3 MiB |
| After first populated view | 260–261 MiB | 138–141 MiB | 4.3 MiB |
| After populated view was evicted, three empty panels retained | 265–267 MiB | 141–143 MiB | 4.4 MiB |

Eviction released leases but did not immediately lower the working set. These small, short runs
do not establish a leak, a per-tab budget or a peak for image-heavy sessions or huge replies.

### Priorities identified by the audit

1. **Fix uncovered scrolling first.** Start a seek when coverage is lost; keep one read in flight
   and coalesce subsequent moves to the newest target. Prefetch adjacent metadata before the
   edge. Verify that continuous movement cannot starve reads or publish stale windows. Preserve
   the source anchor; never fill a distant jump with messages from the wrong position.
2. **Reduce the work before first readable text.** Resolve a single revision-fenced descriptor
   without materializing its neighbors. Return the requested anchor's initial bounded piece page
   with the lease when possible. Prioritize visible bodies over speculative ones. Keep later
   pages lazy and keep the previous consistent generation visible during streaming.
3. **Stop refreshing unrelated state per output change.** Distinguish question, status, position
   and text-extent changes. Coalesce reads of the same version and refresh only the changed tail
   when the active window still covers it. Keep full reconciliation on reconnect and on history
   edits. Verify final-text visibility and follow intent across a Markdown page boundary.
4. **Separate warming from eviction.** Warm in the scroll direction (also within a long message),
   but don't discard immediately on reversal. Trial a small recent-body cache with limits on
   bytes, concurrent opens and leases; keep hidden panels from starting speculative work. Give
   decoded images a separate budget. Size these from scroll traces, not by doubling the existing
   constants. Maintain focus/selection pins and source-based geometry.

Recheck with the same jump, reversal, retained and evicted return cases. Track frames with no
readable rows **and** anchor displacement; request counts and bytes; active leases; JS heap and
process working sets after repeated cycles. Include a slow link, a long code/table reply and
images before picking a memory budget. A finite cache cannot guarantee an instant first frame
at an arbitrary unseen location; ordinary scrolling and short reversals should not expose blanks.

## Remaining qualification

Measure browser and backend separately and end to end on representative long mixed sessions,
large single replies and tool results, concurrent streaming, many tabs, images and contention.
Exercise cold/warm return, reflow/zoom, distant jumps, native selection and copy, hidden and
native minimize/restore lifecycle, failures, repeated detail/tab cycles and resident-memory
recovery. Check Markdown fidelity and hostile input handling, giant inline/table-cell cases,
source/generation consistency and scheduler behavior while execution writes. Logical cache
release is not proof of process-memory recovery; selected cache limits are not a resident
memory ceiling. A historical flat SQLite position probe supported indexed lookup but showed
expensive historical weight corrections; do not infer contention or durability acceptance.

Owner-set provisional targets remain measurements to qualify, not established performance:
input painted within one frame (~16 ms), committed streaming text visible within 100 ms,
no main-thread task over 50 ms while streaming/scrolling, and warm/cold-derived tab return
within 33/100 ms (first formatting of a huge message excepted). The owner accepted output
propagation timing as follow-up for local review. A historical 178–217 ms observation was
append-to-database-commit, not paint, and does not establish a rendering failure. Measure
idle work and backend execution contention as well; determine absolute memory and cache
budgets from evidence rather than treating fixture sizes as hard limits. Use owned isolated
profiles and synthetic data, not live user data or unauthorized model requests.
