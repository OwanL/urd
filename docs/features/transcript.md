# Transcript

The transcript is the readable, linear history of a session. Original source and durable
execution facts are authoritative; formatting structures and viewport caches are disposable.
See [sessions](../architecture/sessions.md), [execution](../architecture/execution.md)
and [UI development](../development/ui.md) for adjacent ownership. Schema 36 is the
durable-data baseline: supported upgrades run on startup, preserve recoverability on
failure and never reset data. Browser-persisted UI state is separately versioned and
incompatible state is discarded rather than migrated.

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
consumed it. Pending cancellation/recovery presentation and the exact observable promotion
boundary still need care without weakening durable input receipts.

Provider-supplied partial tool arguments can appear as provisional `tool-draft` updates
before execution. They are not durable calls, may be incomplete JSON and do not authorize
execution. Validated reservation promotes a matching draft; failure, stop or retry discards
it. Providers without incremental input do not get invented streaming. Unfinished drafts
can be lost on backend crash. Running-tool progress is transient and bounded; completed
inspection reflects the model-facing result, not raw process I/O. UI availability does not
prove the model consumed it. The producer/pruner owns reduction, omission and recall;
transcript display must not independently prune, invent notices or retain a second raw log.
Load details on demand and release their resources when closed.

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
