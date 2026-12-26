# Sessions

## Session core

Keep the existing hierarchy. Main and auxiliary requests share [turn ordering](#session-loop)
through `SessionLoop` rather than another base class. The [execution](execution.md#session-execution)
owns the lifetime.

```text
SessionBase
├── PrimarySession
└── SubagentSession
```

The registry, transcript publisher and shutdown path use `SessionBase` for members of the
session tree. `SessionBase` coordinates admission, stored history, starting context, questions
and the current execution through focused collaborators. Keep tree-root operations typed to
`PrimarySession` and pass the manager explicitly rather than discovering it by casting a subagent
runner. **These are target boundaries, not the current wiring:** `SessionBase` still casts the
subagent runner to `SessionManager`, and `PrimarySession.QueuePromptAsync` still forwards through
`SessionBase` to `SessionInputs`. Treat those as open ownership cleanup, not completed refactors.

- `PrimarySession` owns user commands, the prompt queue, history editing, snoozing and control
  of the agent tree.
- `SubagentSession` owns its assignment, inherited resource selection and final report. It has
  its own history, but the parent tool call owns the delegation and cleanup.

Keep differences on the session that understands them. For example, `SelectTitlePrompt` on
`PrimarySession` selects the first user prompt; on `SubagentSession` it selects the assignment,
not the quoted parent context. `SessionExecution` should not branch on session kind to decide.

`TitleGenerator` and `StartingResourcePruner` use `SessionLoop` without inheriting `SessionBase`.
They keep their own records, limited tools and usage attribution under the parent's execution
guard. They have no registry entry, external input queue, independent Stop or resume. The parent
execution starts and joins title work without blocking main requests. `TitleGenerator` supplies rules for
the prompt, validation, one correction and fallback. Tool turns do not consume the correction.

Prepass describes when a session runs, not a separate inheritance layer. `StartingContextBuilder`
discovers resources, excludes protected items and passes typed candidates to the pruner.
The builder runs independent selections concurrently and waits for them to finish. The parent
retains cancellation authority. Tools, skills and instructions share one generic algorithm
with [category-specific pruning rules](context.md#pruning).

Keep [history compaction](context.md#history-compaction) separate. Its one-shot summary
forbids tools. Do not fabricate a request identity or a second history to use the loop.

### Session loop

`SessionLoop` is a shared algorithm, not another task owner. `SessionExecution` uses it for
primary and subagent work. Title and pruning supply different inputs and answer rules. Keep
the order readable in one place so no caller has to remember the safeguards:

1. Obtain the prepared request and record it before provider contact.
2. Stream and validate the response using `LlmResponseRunner`. Provider retries replace only
   the affected attempt. Record the outcome before dispatching any tools.
3. Only an accepted, successful response can authorise calls. Use the accepted attempt's tool
   offer and context stamp. Claim each call before invocation and record its result before
   delivering it to the model. Preserve [scheduling differences](execution.md#tool-dispatch).
4. Apply the session's answer rule. A title may need correction. An accepted title or pruning
   result returns to the caller; it cannot settle the parent execution.

`SessionLoop` returns the turn outcome. It does not claim input, own tasks, manage provider
retries or recover interrupted work. At a main turn boundary `SessionExecution` uses that outcome
and durable readiness to choose the next action. A rejected write is not a decision to finish.

- **Continue** when another model turn is needed, for example to return tool results, deliver
  input that can wake the session or start an explicit continuation.
- **Wait** when no turn is ready but the run still owns work, such as a background tool or
  title generation. `SessionExecution` registers the wait under the session lock and rechecks
  readiness on wake. A title finishing is a reason to recheck, not input for another request.
- **Finish** when neither applies. Recheck under the lock before settling so a late input or
  completion is not lost. Finishing a run does not close the session.

For a running primary or subagent, `SessionBase.CreateNextRequest` checks for steering input,
checks the execution and assigns a request ID under the session lock. `SessionInputs.CollectPending`
coordinates user messages, agent questions and background tool completions. Each source keeps its
own ordering and wake rules. A child can receive a question alongside other work, but a question
alone cannot replace its final report. An idle recipient instead starts its run and creates the
first request together through `QuestionDelivery`.

Storage assigns eligible inputs and captures history in one transaction. If no request is created,
withdraw any question presentation for that request. The execution decides whether to wait or finish
under the session lock, but reconstructs model messages only after releasing both locks. The turn
receives a prepared `LlmRequest`, never the intermediate claim. New input cannot change a request
already in flight. Saving the request does not mean it was sent to the model.

[Pruning](context.md#pruning) is a starting-context prepass, not a step on every request.
Before the first main model call, use the initial prompt or subagent task to select resources,
respecting inherited selections. Ordinary follow-ups reuse the saved starting context. Successful
compaction establishes a new boundary; selection runs on continuation, not at compaction time.

### Failure handling

Handle a failure at the lowest level that understands it. Providers handle connection faults;
tool invocation handles malformed arguments. `SessionLoop` applies the shared response checks
and diagnostics. `SessionExecution` coordinates cancellation, recovery and cleanup. Keep the
operation that failed: a title save is not a tool failure just because both wake the execution.
Specialise only the behaviour that differs: a primary reports to the user, a subagent reports
to its parent, and title and pruning sessions can fall back when selection or generation fails.
A failure to save or clean up is not a failed selection and must not be hidden by a fallback.

Record each diagnostic failure once. A later recovery decision or outcome is a separate fact,
not a reason to log the same exception again. See [local diagnostics](../development/diagnostics.md).

## Ownership and retention

`PrimarySession` accepts ongoing user input. `SubagentSession` is one bounded invocation with
its own model context. Title generation, pruning and compaction remain owned operations.
Independent agent-created sessions, durable assignments and creator-cleanup rules are not selected.

- **Durable facts:** stable IDs, settings, ordered history and revisions, input decisions and
  placement, request/tool results, [context snapshots](context.md), attachment references and
  usage. A title is metadata, not the storage key.
- **Live work:** `SessionManager` owns canonical handles, the registry and shutdown fence. The
  session guard coordinates admission, active execution, Stop and settlement. An execution carries
  its immutable session/execution/history revision through all writes. A primary's tree gate keeps
  live membership stable for Stop and child admission while session guards are taken root to leaf.
  Release the registry before waiting for either kind of guard. Do not join tools, providers or
  cancellation callbacks under the guards. Stale work cannot write to a replacement or recreate a
  closed chat.
- **Presentation:** selection, drafts and bounded page/detail caches are not authority for
  execution. Client disconnect cancels observation, not work. Reopening loads history, not an agent
  run. [Primary working time](execution.md#working-time-attribution) combines measured work across
  executions and never includes host downtime. Settlement and drained interruption atomically
  add the elapsed interval and its bounded category totals once (schema 56). Known legacy elapsed
  time without buckets is unattributed, not inferred. Crash recovery preserves prior committed
  totals and marks an uncheckpointed interval unknown without estimating it. A cold resume starts
  measuring anew; ending a cold pause adds no time. A history edit preserves the totals, and closing
  the chat removes the breakdown. Saved-primary discovery is ID-only, newest-created first in
  pages of up to 60, including legacy empty and unsettled chats but excluding children and
  unaccepted preparations. The opaque ordinal cursor survives deletion of its boundary; later
  pages are not a frozen multi-page snapshot. Discovery hydrates no handles and cannot reconcile
  a lost legacy create acknowledgement. See the [HTTP and event contracts](../development/server.md) and
  [transcript reads](../features/transcript.md).

Conversation history is linear. Editing an earlier prompt replaces the suffix atomically under a
history revision, fences stale callbacks and invalidates affected context and detail. Any affected
execution must be settled before replacement. An edit signals each live descendant directly and
waits for cleanup before starting the replacement. It does not resume an unowned saved run to
replace it. Editing does not roll back filesystem, network or other effects. Compaction does not delete original history; ordinary tab loads do not fetch entire
histories or nested transcripts. Inspect a tool's model-facing input/output on demand, without a
separate analytics recorder. Finished child transcripts are read-only, reachable from the owning
call and retained with the containing chat unless removed by history replacement.

Closing an idle chat is final: delete its conversation, tool and child history; clean up its owned
processes and attachment references; retain only compact [usage summaries](../features/usage.md)
and, for a prepared chat, its closed identity. There is no readable or resumable archive. Keep
still-referenced attachments/attribution as needed by other open chats. Closing a client or hiding a tab is not closing a chat. Idle-only **snooze**
persists a deadline and preserves history; it releases session browser resources, and restore or
expiry returns visibility without stealing focus or starting an AI turn. Pending questions, queued
compaction, pending input or unsettled/fenced work make the chat ineligible. Failed browser cleanup
must not silently strand the chat.

## Input and continuation

New chat begins as a local untabbed draft; the host has no session until the first Send attempt
prepares a primary under a client-chosen identity. Preparation freezes initial directory and
provider scope, permits addressed settings and attachments, and starts no execution. It assigns
no discovery ordinal. Its first Accepted human message atomically saves the input, run, receipt
and discovery ordinal; only then do listing and the shared layout expose it to other clients.
Refusal leaves it unlisted. Legacy create still produces a visible empty chat immediately.

Lookup and an explicit retry of the original preparation can reconcile a lost acknowledgement,
including after restart. A changed request under the same identity conflicts. Edits to the
prepared session's settings are separate from the preparation identity. There is no automatic
expiry; explicit closure deletes the prepared data and retains a GUID-only tombstone so a delayed
retry cannot resurrect it.

A Send has a submission ID, expected history revision, payload and model selection as applicable.
Admission saves the decision and execution identity together, not an LLM result. Exact retries and
receipt reads return the original decision without starting work; conflicting reuse is rejected.
Reconcile a lost acknowledgement against its original identity, including while busy, rather than
declaring rejection or minting a fresh submission. Revision, busy capacity and stopping refusals are
durable decisions.

An established chat can save prompts in its durable FIFO queue independently of execution
admission. The queue belongs to the session, not the window, and its retained receipt does not
promise provider delivery. Exact retries cannot requeue removed or already dispatched prompts.
Users can remove one unclaimed prompt or clear the queue. Request claiming and removal share the
session guard; clearing does not affect a request that already claimed input.

The dispatcher steers the live execution at the next safe request boundary, after the tool-result
batch or a no-tool reply. The live run still allows up to eight nonterminal deliveries; surplus
prompts stay in the queue. A prompt with different model settings waits for an eligible new run.
Manual compaction delays dispatch until it finishes. Temporarily unavailable admission does not
prevent saving a prompt. A queued prompt keeps its original receipt identity but uses the chat's
current history when it is admitted. [Send-attempt recording](execution.md#send-attempt-and-result-recording)
distinguishes acceptance, local provider attempt and delivery. Clients submitting a known-not-sent
input again must use a new identity. Retrying an uncertain submission instead reuses the exact
original identity and payload. The workspace offers receipt recovery, not a not-sent resend action.

**Continue** is a deliberate input-less run against an idle, nonempty chat's exact history revision
and last execution. Its model and identity are durable; retries/receipt reads never restart it. It
omits only a failed, cancelled or dangling final assistant message from model context, not earlier
errors, successful replies or paired tool results. The omission survives reopen without changing the
visible transcript or repeating tools. Ordinary Send and compaction do not create it.

**Scheduled follow-ups are an unimplemented target, not delivered work.** Preserve the deadline of
an explicit delayed request across backend restarts. Run due, known-undispatched work automatically
through ordinary admission once the backend is available; discard closed targets rather than reopen
them. Tie dispatch identity to input admission so recovery can distinguish a never-dispatched
request from already-admitted input and uncertain effects. Never replay uncertain delivery or
effects. Snooze remains idle-only; its interaction with pending follow-ups and exact
scheduler/admission mechanics still need design. This is not a general trigger system, after-run
queue or exactly-once external-effect guarantee.

## Stop, recovery and shutdown

Interrupt addresses the initiating operation before an execution is visible, or an exact execution
generation after admission. A request acknowledgement is saved intent, not completed cleanup.
Wrong or stale IDs cannot stop later work. An operation-addressed Interrupt received before a direct
Send or Continue durably prevents that exact admission. After admission, its immutable mapping
selects the actual execution and resume generation, including steering into an existing run.
Receipt retries never retarget a successor. Before first-Send dispatch, the browser can cancel its
local preparation/upload workflow without losing the draft; cancellation of observation alone
never establishes that a submitted command was rejected. On a live primary, Stop saves an interrupt checkpoint
and cancels and joins the whole work tree: provider calls, tools, title/pruning and bounded
descendants. Provider pauses in that tree do not turn Stop into End. New prompts can be queued
while interruption drains, but dispatch waits for an explicit Resume. Resume uses the Continue
command and can be accepted before cleanup finishes. Its saved intent targets the exact interrupt
checkpoint; the old owner and queue hold remain until the whole tree drains safely. The resumed
run then receives held prompts through ordinary queue admission. Interrupting a pending Resume
cancels that exact intent and leaves the queue held. Stale commands and receipt retries cannot
resume or interrupt a later transition. The UI has no separate End paused run step; the legacy
terminal `endPaused` API remains available to existing callers, but ending an explicitly interrupted
saved run requires its exact interrupt checkpoint and retains a queue-only hold. It cannot release
held prompts or end a later checkpoint of the same run.

A queued Send can be interrupted before it has an execution. This creates a durable, addressed
queue-only checkpoint: appending or clearing prompts does not release it, and restart preserves it.
Resume compare-clears that exact checkpoint, including when the queue is empty, then ordinary
dispatch proceeds. Queue Resume has its own operation identity so it can be interrupted without
waiting for its acknowledgement. Its first eligible dispatch is bound atomically to the release;
an empty release cannot capture a future unrelated Send. Neither a queue hold nor an old input's
interrupt may stop an unrelated execution. Queue receipt identities and FIFO order are preserved.
The browser journals queue-start and release identities across reload, including the gap after an
enqueue acknowledgement and before execution observation. Reconciliation reads exact receipts and
fresh session state; it does not replay uncertain commands. Redispatch retains the input's original
generation association, and pre-schema-72 admissions have no inferred association. A stale
operation receipt never authorizes stopping whichever execution is now current.

Interruption fences new tool starts. A running `ask_user` cannot publish a question after that
fence, even if cancellation has not reached the call yet. Other unowned unresolved work is
unavailable, not fictitiously settled. Child registration and assignment start are fenced against
the entire live owning lineage. Failed intent persistence still triggers local cancellation but
not a durable acknowledgement.

During a live interrupt, a tool result received before its execution's interrupt is preserved,
even if formatting or saving finishes during the drain. File edits and writes can also confirm
whether they saved a change while Stop was draining. Other results first received after the
interrupt do not resolve the call. Started calls still without results are recorded as failed with
`interrupted; may or may not have run`, except for pending delegations with saved child runs.
Processes intentionally left by previously completed shell calls are chat-owned survivors, not
part of Interrupt; [process ownership](execution.md#file-and-shell-tools) defines their cleanup.
Quota/billing and expired provider waits park only affected work, preserving the execution and its
owning calls while healthy work can continue. A compatible queued prompt may resume a provider
pause and steer the same execution. This is distinct from an explicit Stop, which holds dispatch
until the user releases the run. Continue uses the saved model and reasoning settings. Receipt
replay does not resume a later pause, and children cannot resume independently.

Host startup explicitly recovers interrupted runs under the data-directory lease, before admitting
later work. Opening the store alone does not recover it. Saved trees stay paused until an explicit
resume or legacy terminal Stop. Startup revokes an accepted but still-pending Resume intent; its
receipt remains readable without restarting work. Once Resume has been applied and its pause
cleared, an abrupt crash follows ordinary unfinished-run recovery instead: claimed inputs and
uncertain effects are not replayed, while provably unclaimed prompts can return to the queue.
A known interrupt-drain fault fences the tree from resume; it does not
claim cleanup finished. Such trees and other unfinished runs follow failure recovery. Recovery
keeps committed history, restores the saved preview for a retracted auxiliary response, and
distinguishes unstarted calls from unknown effects without replaying tools. A new
instruction neither verifies nor retries an old effect. Exact uncertain-effect resolution UI is open.

Shutdown fences new work and waits for child admissions that had already passed the fence but may
not have published their handles. It then snapshots, interrupts and drains live trees without
settling them, and cleans chat-owned shell survivors before the host disposes shared dependencies.
It does not close saved chats. Repeated shutdown calls join one retained outcome; cancelling a
caller's wait does not cancel shutdown. Reads and retained
receipts remain available while draining; new input is refused even on handles obtained before
the shutdown fence. See
[backend development](../development/backend.md) for source entrypoints and
[testing](../development/testing.md) for current coverage.

## Bounded delegation

`subagent` takes a self-contained `task`, `bucket` (`small`, `medium`, `large`) and required
`includeUserInput`. When true, quote only human messages and answered `ask_user` exchanges visible
at the invoking request's attempted input boundary, including question/context/choices. An
image-capable receiving model gets attached human images through child-scoped references to the
existing managed files. A text-only route receives an omission marker instead; a later nested
agent cannot recover those images. Each nested delegation opts in again. When false, inherit no
parent history. No exact-model, caller-title, working-directory, named-role or full-history option.
Child [starting context](context.md) is separate from inherited human history.

The primary inherits the Settings default provider scope and can change it live. Automatic allows
available connections; an explicit list restricts to that list, and an empty list disables
delegation and compaction. Main chat and primary prepass selection are separate. Child main/prepass
calls use eligible saved assignments for the requested bucket, picked randomly when multiple apply,
with saved reasoning (high by default). For a new child's main model, a down connection triggers
[same-bucket fallback](provider-resilience.md#provider-pause-and-subagent-start-fallback); if no
alternative qualifies, the original connection's queue applies. Do not derive substitutes from
catalogs, switch tiers or widen scope. Recheck provider scope and depth for new work at exposure and
admission; changing either does not cancel admitted children. Default depth is four subagent levels;
zero disables delegation, and depth is not a sibling count limit. See [providers](../features/providers.md)
for model settings and opt-in setup suggestions.

A foreground or background invocation owns its child and descendants until the child's final
response and pending background calls are finished. The tool returns that report or a failure, not
intermediate activity or a structured workflow result. Waiting children stay owned; an intentional
background call can keep a child live, delaying the report. A successful tool-free reply seals the
report once no task work requires continuation, including pending tool results. Under the same
guard as question admission, close the child's mailbox: queued and new questions fail with
`The agent has finished.` and cannot start another model turn, even during remaining auxiliary
cleanup. Primary-chat wake behavior is unchanged. Disposed children are no longer listed/wakeable
and cannot receive another task, but their transcripts remain inspectable. No peer registry,
polling, broadcasts, direct sibling messaging or shared task board is selected.

## Agent communication

Request/reply is exceptional coordination, not the delegation mechanism. Parent/child and sparse
primary-to-primary questions use the same safe-boundary insertion path as steering. Questions never
interrupt an in-flight model request or tool. The runtime supplies sender identity; agent text is
not user consent. Only primaries can call `ask_user`. A child asks its parent or reports the
blocker; it cannot solicit or relay approval for another agent's protected action.

- `list_agents` lists live titles, idle/active/waiting state and parent title if present. It marks
  the caller with `(you)`, which is not part of the title. Disposed chats are excluded.
  `ask_agent(recipient, prompt, wake)` takes an exact current title or the
  relationship alias `parent`. Only `recipient` is advertised. Accept `recipient_name` if
  `recipient` is absent; if both are present, require identical strings. Resolve once to the
  internal ID, retain the original arguments and reject ambiguity/placeholders. First-message-only
  [title preparation](context.md#first-message-title) publishes the default address. Renaming a
  primary changes its address for future lookups, not the recipient of an already resolved question.
  Sender labels in saved questions reflect the current title.
- `wake: true` can start an idle or waiting recipient like new input and blocks the caller unless
  backgrounded. `wake: false` always runs in the background and requires a live recipient execution;
  it does not start or resume the recipient. Either way, the ask stays pending until answered,
  failed or cancelled. Background execution lets the sender keep working, not finish with the ask
  outstanding. A non-waking ask is opportunistic, not fire-and-forget: it remains pending and can
  hold a child open while its recipient is parked. The tool API has no single-call cancellation;
  whether an unanswered ask should be individually cancellable or retire on attempted final report
  remains open.
- A background child can wake its parked parent to ask a question. Delivery stays FIFO; an
  already-presented unanswered head cannot trigger another turn on its own. A foreground child
  or descendant cannot ask an ancestor blocked on that delegation, even via a background ask.
  Reject other blocking dependency cycles, including waits that would turn an outstanding
  nonblocking ask into a cycle. Release dependencies on answer, failure or cancellation.
- Each recipient has one current question; queue others in arrival order. `answer_agent(answer)`
  can answer only the question presented to its current request. A stale or late answer fails rather
  than consuming the next queued question. An unanswered presented question fails if its run ends.
  If the run fails before presenting a waking question, report it undelivered rather than starting
  another run. An unpresented non-waking question fails if the recipient's work ends without a
  follow-on run. It never appears in the recipient's transcript. Stop on a primary can leave
  unpresented waking questions queued. A finishing child fails everything that remains.

Queues and routing are live only. Persist the presented exchange and normal tool evidence, not a
durable mailbox. Compaction retains/re-presents the current question, and outstanding asks retain
their IDs and full input like other pending calls. Restart interrupts questions/asks without
restoring or replaying them. The transcript distinguishes agent exchanges from human inputs. One-way
notices are not selected; do not treat a question as a durable notification channel.

## Qualification still needed

Open verification: qualify ownership under representative nested fan-out, concurrent clients and
noncooperative external work; scripted tests do not establish leak-free cleanup for every
integration. Scheduled admission/recovery and snooze interaction remain design work. See
[overview](overview.md#durable-data) for process-crash durability,
[execution](execution.md#qualification) for tool/provider limits and
[local diagnostics](../development/diagnostics.md) for shipped diagnostic limits.
