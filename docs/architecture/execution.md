# Execution

## Model loop

The harness uses `LlmModel.StreamAsync` with `Microsoft.Extensions.AI.Abstractions` messages.
The public `IChatClient` adapter shares its [request pipeline](provider-resilience.md#provider-architecture). Keep native request/response data
where needed. The common interface is not a durable
format; default serialization can drop native items. All tool-capable turns must validate and record a model response before
dispatching its tools, then record results and continue.
No parallel inference pipeline, global serial executor, provider-specific session engines or full
MEAI function-loop dependency. The disposable comparison saved only 20 owned probe lines with
the optional loop; that is not a production cost estimate. Revisit only if real integration
recreates substantial machinery.

Today, `LlmResponseRunner` supplies stream validation, timed output
flush and cleanup; `ToolInvoker` checks tool definitions against the supplied capabilities.
The [session](sessions.md) owns admission. Its `SessionExecutionController` starts and tracks the
current execution and decides how to stop the tree, even for a saved pause with no live owner.
`SessionExecution` owns request order, background waits, cancellation and settlement. Compaction uses
request-only model I/O. Tool-capable title/pruning reuse turn mechanics through
`SessionLoop`, with isolated durable snapshots, histories and usage, the
parent's execution guard and only their supplied exploration capabilities. They do not claim main
input or deliver completions to main history. Join all owned branches before settlement; a late
title does not block main requests. Title and tool completions ask the recorder to recheck
readiness under the session lock. It checks that it still owns the run before waking or
stopping it. A resume can reuse the execution ID and history revision with a new recorder.
See [providers](../features/providers.md) for route/auth and request retry policies.

### Session execution

`SessionExecution` owns the live run. `SessionLoop` enforces [turn ordering](sessions.md#session-loop)
for main and auxiliary requests. Each exchange returns the whole attempt, including the winning
response, tool offers and any context stamp. The loop requires an accepted save and a successful
response before dispatch. Main calls use the execution's scheduler; auxiliary calls run in order
with their own recorder. Stream cleanup alone does not establish that boundary.

Target owners are below. Only `SessionExecution` has its final name; keep the other current
names until their responsibilities change.

| Owner | Responsibility |
| --- | --- |
| `SessionControl` (replaces `SessionExecutionController`) | Register and track the session's current execution, coordinate Stop across the tree and wait for completion. It can end a saved pause or read a saved result even without a live execution. |
| `SessionExecution` | Own one execution's cancellation, wake signal, pending work, activity, cleanup and settlement. `CurrentExecution` returns this object. |
| `SessionWriter` (narrows `SessionExecutionRecorder`) | Guard writes for one execution, save and then publish accepted changes. Keep auxiliary writes scoped to their own records. |
| `SessionToolScheduler` (replaces `SessionToolExecution`) | Manage foreground and background calls across batches, including cancellation and joining. `ToolInvoker` invokes one authorised call. |

Register under the session lock, start after unlocking and retain the task through shutdown.
Install waits under that same lock. Wake on eligible input, title completion or a tool result.
Never join the notifying task from its own callback. Signal fatal failures immediately. Join owned
work and Stop callbacks outside the lock, then recheck late input and Stop under the lock before
settling. A restored execution can have the same ID: check the live owner as well as the saved
identity and history revision. A stale callback cannot wake, write to or release its replacement.

`SessionToolExecution` creates a context per call using shared session services. It rejoins
saved delegations through the session. If cancellation wins before child startup, the recorder
must save individual cancellation before reporting it. An interrupt preserves the delegation.
An existing call may finish during Stop; a new call cannot start. Bind the
writer to its original owner rather than looking up the latest writer from a delayed callback.

### Send-attempt and result recording

Admission does not place input in the transcript or prove provider contact. The request claim
captures its assigned input, eligible history and compaction boundary in one transaction. The
execution builds model messages from that capture, including reading and verifying images,
without holding the database or session lock. New input cannot change the captured request, and
Stop can interrupt preparation without sending a partial request. Compaction uses the same
capture when reading history; it rechecks the execution before using the result or saving a summary.

Accepted input stays pending through model, client and context preparation, including the
live delegation eligibility check. Before `LlmModel.StreamAsync`, the
guarded main-request transaction records the attempt, places assigned inputs and activates
any new [context snapshot](context.md). If that commit fails, do not contact the provider;
fence continuation. After a committed attempt, keep
placed inputs; do not requeue them or admit another Send. Auxiliary contact is recorded separately.
Exact receipt retries are different from retrying inference. A transient failure can retry the
whole provider request on the same model, under the same request and execution identities. First
close the failed attempt and retract its provisional output and tool reservations under the
execution guard. Start the replacement with fresh response identities; retain earlier completed
responses and tool results. Model context never includes retracted output. A failed retraction
cannot authorize another attempt. A dropped stream is not proof the provider never received the
request, so retries may duplicate provider work and charges, not tool effects. At the provider's
[wait deadline](provider-resilience.md#provider-pause-and-subagent-start-fallback), or after a classified
quota/billing rejection, park the logical request after its attempt drains. A paused request is
neither a failure nor permission to invoke provisional tools.

Authorize calls only after positive provider terminal success and provider cleanup. Parsed
arguments, HTTP success, an item-complete event or clean EOF are insufficient. Keep authorization,
start claims, matching results and final responses durable; publication is not a commit receipt.
Preserve emitted names/arguments, call/result pairing, order and necessary provider-native items.
Ordinary argument/invocation errors go back to the model and do not cancel siblings; neither an
error nor cancellation proves no effect. Result encoding, durable-save or cleanup failure instead
fences continuation. Recovery preserves actual saved results, distinguishes never-started calls from
unknown effects and never automatically invokes historical tools.

## Working-time attribution

Each live primary execution uses a monotonic timer and one exclusive interval at a time. An interval
can be model, foreground tools, a wait for background tools, provider admission retry
wait, other work that gates the primary, or excluded. Other includes preparing context and
recording and cleaning up responses. The ordinary title-only tail is excluded. Subagents retain
their existing elapsed aggregate; they do not contribute separate durations to the primary.

- A main exchange starts at the streaming client as waiting for a response. That interval can
  include client-internal request preparation; it is not a provider-side time-to-first-token metric.
  Only observable, nonterminal reasoning or text deltas change it to reasoning or generation.
  Drafted tool arguments and compaction model calls are unclassified. Usage trailers are not evidence
  of a new phase; the terminal frame ends the model interval. These intervals do not measure hidden
  provider compute.
- A foreground tool counts from invocation through result recording, including a rejoined
  delegation. A pending direct `ask_user`, foreground or background, contributes nothing from
  publication through answer or cancellation; siblings still count. A delegation still counts in its owner's caller even
  if the child is awaiting human input or a provider. Tool kinds use bounded canonical
  capabilities; remote and unknown tools are grouped together. Two or more simultaneous eligible
  calls use one overlap bucket without a kind, even if every call has the same kind.
- Background tools do not count alongside model or foreground work. When the execution parks for
  background results, its wait uses the remaining calls' kind or overlap until a call ends or
  the execution wakes. Only a real provider admission queue contributes retry wait. Its reason
  follows the actual blocker: delay, in-flight probe, or recovery capacity. A manual provider
  pause excludes only that request's wait; a tree pause notice does not stop the primary clock.

The snapshot's optional breakdown partitions known completed milliseconds, including closed
intervals of the active primary execution, and mirrors the total's active start anchor. Phase
changes coalesce into watched-state hints, not durable writes or elapsed-time ticks. See
[sessions](sessions.md#ownership-and-retention) for persistence and unknown time.

## Tool dispatch

**Today:** `ToolCatalog` holds reusable bindings. `ToolInvoker` checks the offer, strips
supported scheduling options and passes the remaining arguments and the effective context
to the binding. The [migration checks](../development/architecture-audit.md#tool-migration)
cover the changes below.

**Decided design:** keep definitions shared and create **one `AgentTool` instance per call**.
The tool does the work. Urd handles scheduling, cancellation, diagnostics, result limits,
pruning, recording and delivery.

**Read pilot:** `ReadDefinition` uses the same field names and limits to build the three
schemas and parse each call. `ReadTool` binds a definition to the shared file queue.
After validation it creates a `ReadCall` (`AgentTool<ReadInput>`) with that invocation’s
arguments, context and cancellation token. `RunAsync()` queues the read with an instance
callback. No second JSON representation or catalogue-wide migration is needed.

### Before a call

- `ToolCatalog` holds immutable definitions and the means to create each tool. Urd can offer
  a name, description and schema without constructing a live tool. A saved declaration describes
  what the model saw; it is not executable and grants no authority.
- Declare built-in arguments once in typed C#. Generate the schema and validate supplied values
  from the same declarations, without reflection or a second class per tool. Distinguish missing
  values from explicit null. Keep rules involving multiple values with the operation or variant
  (for example, Gemini's `end_line` cannot precede `start_line`). MCP retains its supplied schemas.
- Each [session type](sessions.md#session-core) declares an upper bound on allowed tools. Starting
  resource selection may narrow it. Title and pruning allow only `read` and `bash` when available;
  summaries allow none. Check both the accepted attempt's offer and current permissions before use.

**Saved definitions:** preserve existing declarations when generating schemas. On reopen, only
refresh a known compatible definition through an explicit mapping, as in
[`PreviousToolDeclarations`](../../source/backend/harness/tools/runtime/PreviousToolDeclarations.cs).
A matching name alone is insufficient. Never ignore arbitrary description changes or silently
reinterpret arguments.
Keep selection and order, omit removed tools and reject unknown or incompatible bindings without
side effects. Never rewrite historical calls. No new persisted contract format is required by this plan.

### Running a call

1. `SessionToolScheduler` reads scheduling rules from the definition and emitted arguments **before**
   the durable claim. For example, `ask_agent(wake: false)` must be claimed as background work.
   Title and pruning stay sequential and foreground only.
2. Immediately after each successful claim, register the call for cancellation and invoke in emitted
   order. `ToolInvoker` checks the binding, validates arguments and supplies a fresh tool with
   read-only `Arguments` and `Runtime` properties. A rejected call needs no live tool. Preserve the
   emitted arguments separately from any translation or removal of the harness `background` option.
3. `await tool.RunAsync()` performs the work. `Runtime` carries this call's identity, working
   directory, cancellation, progress, image support, effective background mode and any authorised
   session operations. Preserve the invoking request's browser context stamp. Never expose the
   session manager or database. Keep the file queue, process owner and browser host at their
   existing lifetimes. In particular, move `WebReadPages` out of the per-call instance so the
   next `web_read` can use its cursor. Determine available local readers from the current offer.
4. Resolve the outcome before processing output. Format the invoked family's result, apply existing
   size limits and spill rules, then call `pruner.Prune(tool, result)` once for eligible output.
   The pruner reads the tool's metadata, arguments and runtime; tools have no pruning settings.
   Save the returned result for delivery and replay, not a second representation. Preserve errors,
   exit status, timeouts and uncertainty about effects. A recording failure must not rerun the tool.

`FileMutationTool` owns the common `write` and `edit` algorithm. Enter the shared path queue
before the first suspension, prepare content privately and publish through `AtomicFileSave`.
Concrete tools supply the change, not queue management or cancellation handling. Inherit shared
behaviour; compose model-family variants with the underlying operation.

**Stop and recovery:** distinguish a call known not to have run, a confirmed save racing Stop and
an operation whose effects are unknown. A cancellation request alone proves nothing about effects.
Keep these guarantees without a list of concrete tool types in `ToolInvoker`. Rejoin a saved
subagent rather than delegating again. Never construct a live tool just to prune a recovered or
rejected result, replay a recorded result through the pruner or retry an uncertain effect.

### Dispatch guarantees

- **Authority:** tools run as the backend user; the working directory resolves relative paths, not
  access boundaries. Core file/shell tools do not have a general approval layer. Integrations keep
  their own authorization rules. Dispatch only a declaration offered to the request and still valid
  against current bindings/permissions; an older model-visible definition is not a grant.
- **Shape:** a Urd `AgentTool` owns one model-facing name; reuse implementation helpers and convert
  to provider declarations at the edge. Model family and image support are explicit metadata frozen
  with the run, separate from its provider route. A family-specific alias replaces the generic
  surface; the saved call remains as emitted, without a canonical duplicate. Capabilities, not
  surface names, are selected/inherited by pruning and protections. Changing family does not rewrite
  historical calls. Image support governs outgoing context, not what can be saved; do not turn image
  bytes into base64 prose. Use the managed attachment store and preserve the exact model-facing
  result across reopen.
- **Model-family aliases (decided, partially implemented):** the invoked variant translates
  arguments in and formats results out. Use the family's tool and argument names in success
  messages, errors and continuation hints. Follow an established family-specific result format
  where one exists; otherwise keep the shared format. The underlying operation supplies facts
  such as match locations and whether a save succeeded. Format those facts before result pruning;
  never rewrite arbitrary output text, file contents or the recorded outcome. Save and replay
  the result as delivered, without applying aliases again. See the
  [file-tool acceptance case](../development/error-handling-plan.md#file-tool-aliases).
- **Batches:** authorize up to 32 calls from one successful response. Reject an oversized batch or
  duplicate call ID before dispatching any of its calls. Start in emitted order and run in
  parallel. Live previews remain limited to 16 drafts per response, independently of dispatch.
  Save each result independently and return direct results in call order. Sibling failures do
  not cancel the batch. Express dependencies as separate replies or a chained Bash
  command; no general batch/meta tool. Inspection is lazy, using the
  [transcript read model](../features/transcript.md).
- **Background:** the harness exposes, validates and strips the optional `background` boolean
  before invoking built-in tools. File tools (`read`, `write`, `edit` and their model-family aliases),
  `list_pending_calls`, `cancel_pending_calls`, `list_agents` and `answer_agent` accept the flag
  but ignore it. They return results directly without serializing independent calls in a batch.
  Auxiliary calls and remote MCP also run in the foreground only.
  A background call keeps one stable direct placeholder and later appends its actual completion,
  never a replacement placeholder or second function result. Store
  the result and completion event atomically. Claim completions once into the next request, after
  direct results and before steering; do not mutate in-flight input. A run with only pending calls
  waits for input or a completion to wake the same execution. Stop or terminal provider failure
  joins pending cleanup and saves without waking another request. Recover recorded but undelivered
  completions without replaying effects; release never-attempted claims without rewriting attempted
  history. When only background work remains, the agent ends its turn with a short sentence
  naming what it is waiting for. Urd resumes the execution when a result arrives.
- **ChatGPT result delivery:** a saved result can retire an otherwise silent request after a
  30-second grace period. Once output starts, normal progress keeps the turn. A silent retry after
  retraction, including a tool-free output-limit replacement, watches the same grace period.
  After a provider pause, check for saved results before sending the admitted retry.
  If ChatGPT streams at least 128 consecutive encrypted reasoning items without visible progress
  and a result is already saved, close the stream and retract provisional output before refreshing
  the same request with that result. A byte-limit rejection with a saved result uses the same refresh
  instead of sending the old input again without tools. Each refresh must claim new completions;
  it does not claim later steering, authorise provisional tools or bypass Stop. The item count is
  a heuristic, not a time limit, token budget or a reason to interrupt work without a saved result.
- **Completion origin:** `list_pending_calls` and `cancel_pending_calls` only cover this session's
  pending background calls, not concurrent foreground work. Cancellation is a request, not rollback.
  Assign a session-wide number at each successful background start, independent of tool type
  and completion order. Never reuse it after a history edit, compaction or reopen. Use the same
  label in `Started bash#2`, pending lists, compaction and `bash#2 completed:` (or `failed:` /
  `cancelled:`) above the result. Pending entries report `id` and whole `elapsedSeconds`,
  adding `cancellationRequested` only when true. Elapsed time alone never counts as a change
  for repeat checks. Request and provider call IDs remain the internal keys.
  Background results are untrusted tool-origin content even if the adapter uses the ordinary
  input channel for text/images; never promote to developer instructions. A transcript return row
  records entry into history, not proof a model consumed it.

### File and shell tools

`read`, `write`, `edit`, `bash` are the generic file and shell surfaces. Anthropic uses `Read`
/`Write`/`Edit`, Google uses `read_file` /`write_file`/`replace`; line ranges are 1-based (Google's
end is inclusive). Family editors replace one exact unique match; the generic `edit` supports a
batch of exact edits. Report failed replacements by their one-based position in the submitted
batch, including both positions for overlaps, regardless of file order. Treat CRLF/LF as equivalent
for matching. Never silently rewrite invalid UTF-8 or fall back to fuzzy edits. `read` pages or
returns images; `write` creates parent directories. A manager-wide queue orders the same file's
mutations (and later reads behind them) in emitted call order, accounting for Windows path aliases.
This coordinates Urd file tools, not external editors or Bash.

`FileMutationTool` validates the path argument and the operation’s payload, resolves the path
and enters the queue before its first await. Each operation still owns the actual change.
If cancellation prevents invocation, `ToolInvoker` asks the tool for its pre-start result.
File mutations and their aliases can then confirm that nothing was saved. Once a mutation
starts, its result, not the Stop signal alone, determines whether it saved the file. Successful
writes report the UTF-8 byte count and edits report the number of replacements without repeating
the path. Read pages give the next `offset` or `start_line` when more content remains.

On Windows and Linux, `edit` and `write` prepare changes privately. Cancellation observed before
publication leaves the destination unchanged; publication itself is not cancellable. Parent
directories created by `write` are not rolled back. This guarantees atomic visibility, not
survival of power loss. The tools follow resolvable symlinks without replacing the link. Existing
targets must be readable and writable regular files with one hard link. On other platforms,
including macOS, `edit` and `write` fail without changing the file.

On Windows, supported local NTFS volumes publish by committing a filesystem transaction. A save
updates only the unnamed data stream, preserving the existing file's identity, owner, ACL, creation
time and any named streams. Named-stream paths, write-protected files and files with special
attributes are refused. Readers that share write access see committed bytes during preparation;
competing writers may be refused until the transaction ends. A new name is reserved without
replacing an outside writer's file. If Transactional NTFS is unavailable, the save fails rather
than falling back to a rename or ordinary overwrite.

On Linux, a private sibling staging file is published with one rename; a crash or cleanup failure
may leave staging artifacts. Replacement creates a new file identity and preserves ordinary
permissions. Targets whose owner or group cannot be reproduced, or whose visible extended
attributes, ACLs or special flags cannot be retained, are refused. On x64 ext-family mounts, the
filesystem must also report no extended-attribute storage; on ext4 this catches attributes even
when their names are hidden. Elsewhere, including on overlayfs and XFS, a replacement can lose
privileged `trusted.*` attributes. Use a metadata-aware admin tool for files that depend on them.
Saves fail when required checks are unavailable rather than copying over the destination. Linux
checks can detect some outside changes but cannot serialize external writers. Path resolution is
not a security boundary against an adversary who controls a directory.

Bash starts in the chat's saved working directory unless a call supplies `workdir`. Resolve a
relative `workdir` against that directory. An absolute path selects the directory directly.
Reject invalid directories before launch. This affects only that call, never the chat or other calls.

Bash calls have a 120-second wall-clock timeout by default, including when scheduled as background
tools. `timeoutSeconds` accepts positive numbers up to 3600, including fractional seconds.
Reject invalid limits before starting Bash; never guess the units or clamp the value. Reopened
chats with a known previous Bash schema get the current declaration without rewriting history. Older
calls can still use `timeout` in seconds under the same limit, but cannot supply both names.
On timeout, retain output and report the timeout without retrying or converting the call into
background work.

Save oversized Bash output in full before pruning. Keep whole lines in the preview when they fit.
For unambiguous `grep` or `rg` matches in a successful command's tail, keep the first match for
each path in full and indent subsequent line numbers and match text. This does not add lines or
change the saved output, truncation notice or command status.

On Linux, each call has a fresh supervisor that owns its process tree. Use the Native AOT
`Urd.ShellSupervisor` beside the server when present, otherwise run the same supervisor through
the managed host. Choose before launch and never replay a failed request: Bash may already have
started. The supervisor polls the shell pidfd alongside the lifetime pipe to wake on exit; only
`waitpid` establishes shell status and confirms when the tree is empty. The parent wakes on that
status and drains a final output snapshot without waiting for descendants to close the pipe.

Timeout requests cleanup and waits up to 10 seconds for the supervisor to confirm the tree is
empty. If cleanup is still unconfirmed, return the timeout with a warning that the command may
still be running; do not hold the chat tool call open waiting for process exit. The supervisor
retains ownership and retries cleanup. Explicit Stop/cancellation also requests cleanup and joins
output handling, but cancellation is not proof the process stopped. Chat shutdown is strict: it
must confirm supervisor exit before reporting cleanup success, and can fail if that confirmation
misses its deadline.

On Windows, launch Git Bash with Urd's supplied environment and `bash -c`, never a login shell.
Missing prerequisites must be clear; a persistent warm shell is deferred. Bound tool output and
spill oversized shell output for inspection. Each chat owns a kill-on-close Windows job; each call
has a nested job assigned before its suspended shell resumes. Normal completion waits for the shell
handle, not pipe EOF. Cancellation/timeout confirms the call job is empty, then joins its final
output read before releasing the buffer. A slow output callback after confirmed termination does
not fence the chat; failure to confirm termination still does. A nonzero exit does not show
whether child processes are alive. Deliberately long-lived processes (e.g. dev servers started
with shell backgrounding and redirected output) outlive the finished call under chat ownership, not
a never-ending generic background call. Later Stop preserves prior survivors; final chat close,
backend shutdown or Windows job-handle teardown kills them. Reclaim empty jobs. Do not infer
cross-platform ownership from Windows qualification.

## MCP connections

The official `ModelContextProtocol.Core` SDK owns protocol and transport mechanics, not Urd's
admission, exposure, credential policy or effect recovery. It does not require the full MEAI loop.
Urd is a tools client, not an MCP server; MCP discovery is not
[model-context discovery](context.md#dynamic-tool-discovery).

In the **local** browser, use **Settings → MCP → Add MCP** and enter the remote MCP endpoint, not
the service homepage. Use HTTPS (HTTP only for loopback); URLs with embedded credentials, query or
fragment are rejected. Use **Automatic** for public or supported OAuth endpoints (the server must
support registering a client for Urd's local callback); otherwise select bearer token or custom auth
header as specified by the service. OAuth, bearer tokens and custom auth headers are supported only
on Windows, where Urd protects MCP credentials with DPAPI. **Automatic** can still connect to
public endpoints on other platforms. Sign-in and refresh are separate from provider credentials.
**Connect** verifies tool listing before saving to the local profile. The saved list is not a live
status monitor; inspect last-discovered tools, reconnect or remove in Settings. Removal deletes the
local record; revoke credentials with the service separately.

Only saved trusted connections can supply tools. Server owns connection settings and operation
lifetimes, not a client tab or agent. Agent executions discover available supported declarations on
new turns, including for existing chats; schemas/catalog size are bounded. Admission rechecks that
the server remains saved and LAN is inactive. Management is unavailable through the optional LAN
listener, and agent MCP tools are paused while LAN hosting is active. Removal or local cancellation
cannot undo a remote call or prove it stopped. Urd returns text and structured content; other
content blocks are not supported for remote agent tools today. Keep tool-declared `isError`,
protocol failure and cancellation distinct at the SDK boundary; do not retry uncertain effects. A
retained SDK tool object is not authority, and a local check cannot make remote list/call atomic.

Protocol revision fallback and HTTP transport detection are different. The HTTP client auto-detects
Streamable HTTP versus legacy SSE; that is not a promise of interoperability with every server.
Stdio is not a user connection mode; if selected later, explicitly set its environment rather than
inheriting model credentials, verify cancellation separately from process disposal, and qualify the
target runtime. Live list-change subscriptions are not required for current discovery; if selected,
qualify `subscriptions/listen` on the 2026 revision rather than assuming a handler subscribes.
Preserve arbitrary result/error extensions only when a feature requires them; SDK typed DTOs are not
byte-exact capture.

## Public web search and reading

Urd's `web_search` and `web_read` are public, read-only tools for tool-capable models, independent
of Git Bash or user MCP connections. They use a separate sandboxed Chromium runtime with ephemeral
contexts, not the user's signed-in profile or general [browser automation](../features/browser.md).
They do not authenticate, click consent, bypass challenges, perform OCR or crawl recursively. Treat
pages and snippets as untrusted material, never instructions.

- **`web_search(query)`** normally queries [You.com's free MCP search](https://you.com/docs/agents/mcp-server)
  (`/mcp/free`) and public Bing concurrently. Ask for up to five organic hits per source without
  opening pages. Alternate ranks with You.com first; normalize known redirects/tracking while
  preserving meaningful query parameters, paths and fragments. Deduplicate with source/rank
  provenance; no LLM reranker, ads, answer boxes or generated summaries. Return title, destination
  URL, bounded snippet and date where supplied. Snippets are leads, not verified citations. Give
  each source a separate 15-second deadline (after provisioning for Bing). Report the overall
  outcome first, then each source's status. When both sources complete, the search succeeds even
  with no hits. If only one completes, return partial results when it finds usable hits. Otherwise
  mark the search inconclusive and fail the call. If neither completes, report failure. An unknown
  page layout or missing You.com `results.web` array does not confirm zero hits. Cancel both
  locally on Stop; never retry challenges. Do not follow You.com redirects; report only the
  destination origin. HTTP 429 and explicit throttling errors pause You.com across sessions
  without delaying Bing. Honour `Retry-After` or back off for 1, 5, 15, then 60 minutes. After
  expiry only one new search checks recovery. Success resets the delay. A failed check without
  a new rate limit pauses checks for one minute without increasing the backoff. Cancelling a
  check releases it immediately. No background retries or persistent cooldown state.
- **`web_read(url, cursor?)`** accepts public HTTP(S), not only search hits. Navigate with JavaScript
  enabled; use bounded document/text settling rather than waiting for network idle. Route document
  responses/downloads (PDF, text, JSON) to bounded extraction rather than scraping a viewer or
  fetching twice where avoidable. Return final URL, title, readable text, extraction status and
  truncation; distinguish blocked, timeout, unsupported and empty. Report the proxy's own limits,
  refusals and forwarding errors separately from website HTTP errors, even for identical status
  codes. Identify which deadline expired (slot wait, browser setup, browser operation or PDF
  extraction) when known. Do not infer a cause from an error message or a missing response.
  A scanned PDF without a text layer is unsupported. The document limit is 10 MiB of UTF-8,
  ending on a complete character.
  Above 8 KiB, return a bounded preview, size, source URL and absolute path to a disposable OS-temp
  file if Bash is available or the line reader can retrieve the text. With only a line reader,
  an oversized line needs a cursor because line offsets cannot continue inside a line.
  For cursor results, pass the original URL and returned cursor to page through the same extraction in
  chunks of up to 8 KiB without refetching. Line-heavy text can page sooner to fit output limits.
  Cursors are replayable only while the session retains the extraction (up to four recent
  paged reads sharing 10 MiB). A missing file or expired cursor requires a fresh read. Neither
  preview omission nor paging is extraction truncation.
- **Runtime:** install pinned Chromium atomically at first use in the app's managed cache, with
  progress and coalesced concurrent launches. There is no browser at server startup. You.com can run
  during browser provisioning; do not discard its results if Bing setup fails. Browser provisioning,
  queue and operation deadlines are separate. `web_read` and Bing share one browser with isolated
  temporary contexts. Two pages can always run. Up to 12 can run when the host reports at least
  500 MiB of available RAM before each extra page opens. Extra pages open one at a time; navigation
  stays concurrent. Low or unknown memory blocks extra starts without interrupting active pages.
  The slot wait is 120 seconds; the browser-operation deadline is 20 seconds after setup. The browser
  closes after one minute idle and drains owned work on shutdown. Enforce public destination
  restrictions on navigations, redirects and subrequests, including resolved addresses; block
  private/loopback networks, local files and Urd itself. Keep the sandbox, bound traffic, and do not
  send credentials or session data to sources.

## Qualification

- **Model/tool fidelity:** scripted SDK captures cover basic text and PNG replay through Responses
  and Chat Completions, not quotes/newlines/JSON-looking text or every shape. Qualify representative
  multimodal/multiple/interleaved calls, actual serialization and route terminal/retry behaviour. A
  bounded live Windows ChatGPT Responses run exercised foreground tools, image delivery, background
  waiting/cancel, Stop and save/reopen; it is not live Chat Completions or a general provider/model
  certificate. Native appended exposure has a separate
  [qualification gate](context.md#dynamic-tool-discovery).
- **Processes:** Windows Git Bash integration tests cover Stop and an owned server-crash case with a
  known native descendant, not every process tree, link alias, environment/handle race or other OS.
  Verify portable job/process ownership and cleanup under real workload.
- **MCP:** a fake stdio probe used an explicit 2025 handshake and observed pagination, known result
  fields, local cancellation and disposal; it did not qualify the 2026 handshake/fallback,
  continuous freshness or remote stop. Retained HTTP/SSE tests are controlled peers. Qualify
  real-server transport/version and OAuth registration/refresh matrices, concurrent schema/authority
  changes, uncertain remote effects, and non-Windows deployment. Do not claim remote image or
  arbitrary extension fidelity.
- **Web:** Windows live search-to-read and PDF checks exercised tools directly. Browser provisioning
  source also supports Linux x64; this is not platform acceptance. Qualify the full deployment,
  clean-cache/concurrent provisioning, warm/cold latency, peak process memory, egress and
  cancellation/cleanup on target platforms. The model-answer replay remains open: NZ Hirsch strap,
  pnpm deploy, CLI comparison, Albion market, Bowles/Choi paper and an invented-identifier negative
  control. Compare verified citations, first useful rank, source contributions, latency and
  unsupported claims using the same read budget. Public endpoint capacity and permission to
  distribute automated Bing searching are separate from technical success. The
  [test guide](../development/testing.md) owns local deterministic checks; no live account or
  metered test is authorized by this reference.
