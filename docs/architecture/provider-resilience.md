# Provider resilience and pause/resume

Steps 1–5 have shipped in the backend and step 6 is implemented in the browser. This document also
records the current Stop admission, acknowledgement and recovery-reporting behavior. The current
contracts are in [providers](../features/providers.md), [execution](execution.md#send-attempt-and-result-recording)
and [sessions](sessions.md#stop-recovery-and-shutdown). The design is for one server process on
one machine, not distributed coordination.

## Today

- [`ProviderOperationException.cs`](../../source/backend/harness/providers/ProviderOperationException.cs)
  classifies inference failures. [`ProviderRequests.cs`](../../source/backend/harness/providers/ProviderRequests.cs)
  retries transient failures on the same model, including dropped streams. A retry retracts the
  failed attempt's provisional response before sending again. The shared tracker owns the outage
  deadline; classified quota or billing errors pause the affected request immediately.
- A child failure becomes tool error text through
  [`SubagentRuns`](../../source/backend/harness/sessions/agents/SubagentRuns.cs) and
  [`SubagentTool`](../../source/backend/harness/tools/runtime/SubagentTool.cs). Stop interrupts an
  active primary's tree or ends a paused tree; settled cancellation projects as idle in
  [`SessionStatus.cs`](../../source/backend/harness/sessions/state/SessionStatus.cs). The browser
  submits the action it observed (`interrupt` or `endPaused`); a conflicting state change is stale,
  not permission to perform the other action. An accepted interrupt has a durable ID that correlates
  its receipt with the matching paused checkpoint and later snapshot.
- Startup recovery in [`UrdStore.cs`](../../source/backend/harness/storage/UrdStore.cs) leaves
  saved trees paused and fails other unfinished work. It records uncertain results for started
  tools rather than replaying them.
  [`ModelSelector`](../../source/backend/harness/providers/ModelSelector.cs) chooses randomly
  within a bucket. `ProviderManager`, `ModelSelector` and `SessionManager` are shared by the
  server process in [`Program.cs`](../../source/hosting/server/Program.cs).

## Provider requests and health

- Treat 5xx (including 529 overload), ordinary 429 rate limits, timeouts, connection resets and
  dropped streams as transient. Authentication, invalid requests and content-policy errors are
  permanent; context-length errors retain the existing compaction path. Quota and billing errors
  pause the affected request rather than retrying or tripping provider health.
- Retry transient failures, including after stream output, as a whole request on the same model.
  Discard the failed turn's partial output from model history and the visible transcript before
  retrying; do not execute its tool calls. Only a positively completed response can authorize
  tools. Retrying inference may duplicate provider work or charges, but never replays tool effects.
  Honor `Retry-After`. Convert an HTTP date using the injected wall clock at classification, then
  enforce the resulting delay in monotonic time, just like delta-seconds.
- The server's `ProviderManager` owns one health tracker per saved connection, shared by primary
  and child sessions, including their prepasses and compaction. Diagnostic tests, discovery and
  credentials do not use the queue. A binding or grant replacement clears that connection's health.
  A refresh that changes the OAuth scope set or Copilot endpoint retires the old tracker; queued
  and re-prepared requests must acquire the current tracker. Token-only rotation preserves health.
- Three transient failures in a rolling 30-second window (not necessarily consecutive), or an
  ordinary 429 with a positive `Retry-After`, mark the connection down. Before tripping, all
  ordinary retries share a 0.5–1 second jittered cooldown; this does not throttle fresh healthy
  requests. The existing immediate WebSocket-to-HTTPS fallback still goes through admission,
  bypassing only a healthy connection's ordinary retry cooldown.
- While down, existing attempts may finish, but only one new request may enter as a probe.
  Probe backoff starts at 0.5–1 second and doubles to a 30–60 second jittered cap, with
  `Retry-After` as a minimum (including when it exceeds the cap). A cancelled probe or permanent
  or quota failure releases its slot without changing health. The tracker sends no synthetic probes.
  Anthropic probe pings and usage-only frames do not renew the useful-progress idle deadline.
  A timed-out probe is cancelled and drained before its transient failure releases the slot.
- A successful probe starts recovery at concurrency 1. Each stage needs 10 seconds and a
  successful completion from an attempt admitted into that stage (the probe counts at 1) before
  moving to 2, 4, 8 or, after 8, unbounded. Older attempts still occupy capacity but cannot validate
  a later stage. The tracker reserves only the available slots for queued requests. It settles
  elapsed ramp transitions before classifying completion; display reads never advance the ramp.
  A transient failure during recovery goes back down. Waiting requests stay owned by their
  execution and are cancellable. An optional internal usage observer sees the actual admission
  blocker: retry delay, an in-flight probe, or recovery capacity. Changes and queue removal are
  reported synchronously under the health gate; the observer must not throw or acquire a lock that
  calls back into provider health. Immediate admissions produce no queue event. Provider pause is
  separately reported as manual pause until resume or cancellation; it is not an admission wait.
- `ProviderManager.ReadHealth(connectionId)` reports state, down-since (retained through recovery),
  last useful wire progress or completed reply, a scheduled future probe time or `ProbeEligible`, classified
  reason and optional HTTP status, total waiting requests and counts by attributed agent/session ID.
  Health contains no provider error text, is not persisted and is not yet exposed over HTTP.

### Provider pause and subagent start fallback

- One monotonic ten-minute wait deadline per connection starts at the later of the first
  transient failure in the current streak and the latest useful wire progress or reply. Idle time
  before the streak does not spend the window. Useful progress includes Anthropic tool-argument
  deltas even when nothing is displayed; pings and usage-only updates do not count. Progress
  moves the deadline for all current waiters. A success on a healthy connection counts as useful
  progress but does not erase the streak while retries are queued or their cooldown is still in
  effect, even if the failing request has not yet re-entered the queue. At expiry only still-queued
  waiters on the current tracker are affected, not admitted requests or work on another
  connection. A new request can still probe when eligible; after an idle, exhausted outage,
  its first transient failure starts a fresh window. `ReadHealth` observes but never authorizes
  expiry.
- Quota or billing pause comes from the classified inference failure, after retracting provisional
  output and draining the attempt. Neither passage of time nor recovered provider health resumes a
  paused request. Resuming uses the saved model and normal provider admission; it can pause again.
- When assigning a model to a new subagent, keep the random pick unless its connection's current
  inference tracker says `Down`. Then randomly pick another saved assignment in the **requested
  bucket** whose provider is allowed for the session, catalog-eligible and not `Down`. Never try
  another bucket: the requested tier expresses a capability and cost choice. `Recovering` counts
  as available because the successful probe restored service; ramp limits still govern admission.
- If no same-bucket alternative qualifies, keep the original pick and use normal admission on its
  connection, including the probe queue and ten-minute outage pause. Selection does not reserve an
  admission slot. Record the chosen model as usual; fallback itself is not a parent tool error.
  Do not reselect for running or resumed work. Explicit choices, prepasses and compaction keep
  their existing selection rules.

## Interrupt, persistence and resume

- Stop addresses the observed action as well as the execution ID. The browser sends `expectedAction`
  (`interrupt` for an active unpaused run, `endPaused` for a paused run); if the state no longer matches,
  the server returns `Stale`/409 instead of stopping the newly observed state. A requested interrupt
  receipt carries its `interruptId`; repeated Stop during its drain acknowledges that same ID. The
  primary snapshot exposes that ID with the interrupted pause. The browser only clears the matching
  acknowledgement on drain from a snapshot read begun after acknowledgement, so an older in-flight
  read or a later interrupt cannot impersonate the drain. A fresh read may also show that the command
  no longer applies, for example if another window already resumed the checkpoint. Settled receipts
  identify the settled execution; a paused-tree terminal Stop has no interrupt ID.
- Stop on an active, unpaused primary interrupts the whole tree. It saves pause intent before
  signalling cancellation; acknowledgement does not mean work has drained. Once drained, an
  interrupted in-flight tool is recorded as failed: **interrupted; may or may not have run**. Do not
  replay it: even cancellation does not prove it had no effect. Preserve committed results and
  call/result pairing. A fault while draining any owned descendant revokes the primary's interrupt
  checkpoint, fences the tree for recovery and publishes needs-attention to the primary; it is not
  reported as a successfully drained pause. The snapshot keeps the unsettled run and stop fence but
  has no interrupted pause; the browser clears the pending Stop acknowledgement on recovery state.
- Stop on a paused tree is terminal, including a live provider pause or an interrupted tree after
  its drain. It retires pending inputs without rewriting their receipts, and can cancel a saved
  tree directly after restart without starting a driver. A provider pause by itself parks only
  the affected requests; healthy work can continue until Stop or shutdown. Provider health and queue
  waits remain live independently of the pause: the chat can show outstanding retry/queue rows for
  other agents/providers alongside the pause notice, while the global provider warning continues to
  reflect current health.
- A newly accepted prompt on the primary preserves the old input and adds steering to the same
  execution (during manual compaction it queues behind it), then resumes the tree. A Continue
  explicitly targets either the unsettled run (resume without adding input) or settled history
  (start a new run). A stale resume cannot start a new run after terminal Stop. Send must exactly
  match the saved selection, including connection, model and reasoning effort; Continue keeps the
  saved selection regardless of the validated local picker value. Neither rechecking nor replaying a
  receipt resumes a later pause. Neither admits fresh work while the interruption is draining.
  Children cannot resume independently. Their reports return through the original pending calls with
  the normal output limit and spill behavior. Recovered child admission and start are fenced against
  Stop and shutdown; a recovery or result-save fault cancels and joins siblings.
- Shutdown fences new work, interrupts and drains live trees, and leaves them paused, without
  reviving already terminal or faulted work. Startup keeps saved pauses paused and does not start
  work. Schema 54 adds durable interruption notices without a provider identity; SQLite owns
  pause checkpoints and input-less resume receipts. Recovery retains saved request inputs and
  committed results, retracts unfinished responses and records uncertain tools outside the saved
  child ownership chain. Cold resume reuses committed starting context. An uncommitted prepass
  falls back to non-model context instead of replaying its tools.

## Presentation

- A global warning beside the workspace controls appears after a provider is continuously
  `Down` for at least 30 seconds. Its popover shows provider status, failure, down time, retry or
  probe state, and affected chats with agent counts. A connected workspace polls every two seconds.
  A successful probe entering `Recovering` clears that provider's warning on the next read even
  though ramp limits and `DownSince` remain. A probe eligible to run has no countdown.
- Retry and queue feedback appears at the transcript tail, for example: “Waiting on Anthropic:
  overloaded. Retrying (attempt 5, next in 40s). Will pause at 10:51 if it doesn’t recover.”
  Work assigned to another provider by same-bucket fallback is not counted against the down
  provider unless it actually waits there.
- A paused tab and its transcript identify the pause independently of current provider health and
  can show live provider retry/queue rows at the same time. A tab outside the observation limit
  keeps its last-known paused status without counting as running or generating unread completion.
  The transcript distinguishes outage, quota or billing limits, and interruption. It offers
  “Send a message or Continue to resume” only when the saved provider and current settings allow
  resume. A disconnected or recovery-required run does not promise a resume. When available, Send or
  **Continue** resumes the same run on its saved model and reasoning settings. A different local
  model choice does not replace the saved selection. Use **Stop paused run** to end the run before
  choosing another model; there is no separate Resume button. Provider warning, retry/deadline and
  prepass clock labels use the same local `HH:mm` formatter.

## Backend surface

- `SessionSnapshot.pauses` lists notices by provider and reason with affected agent counts; it is
  omitted if empty. Primary notices aggregate the tree, so `paused` does not imply that every
  agent stopped. Session status SSE events carry the same notices (null clears them).
- `unsettledExecutionId` identifies the existing run; `canContinue` allows a primary to resume it
  through Continue. The existing endpoint uses `resumePaused` to bind admission to the intended
  state and returns the paused execution ID for a resume, or the operation ID for a new run.
- The addressed Stop command requires `expectedAction` and returns a `StopReceipt` with the
  addressed execution ID, status, optional outcome, action and optional `interruptId`. `Requested`
  and `Settled` return 200; `NotFound` returns 404; `Unavailable` and `Stale` return 409. The
  tree-wide `Interrupted` notice has no provider identity. An accepted interrupt ID is persisted on
  the primary pause and exposed as `interruptId` in its snapshot. After drain, the interrupted
  snapshot has `stopRequested: false`, that same ID and the same unsettled execution ID; the browser
  correlates a fresh snapshot with the receipt before clearing its acknowledgement. Faulted drain
  instead removes the pause, marks recovery required and publishes that primary change.
- `GET /api/providers/health` reads in-memory inference health and attributes waiting agents to
  their owning chats. It neither tests provider connections nor refreshes credentials or catalogs.
  The response is display-only; it is not an admission decision or an account connectivity check.

## Delivery plan

1. **Shipped — Classification and mid-stream retry:** distinguish transient, permanent and quota
   failures; retract failed attempts and retry without executing their tools.
2. **Shipped — Provider health:** shared tracker, cancellable queue, single probe and gradual ramp.
3. **Implemented — Provider pause:** the shared outage deadline and immediate quota/billing pause
   preserve affected work for an explicit resume through the primary.
4. **Shipped — Interrupt and resume:** pause the whole tree on interrupt, resume it only via the main
   session, and recover paused trees on restart, preserving uncertain tool results and pending
   child reports.
5. **Shipped — Subagent start fallback:** avoid down providers within the requested bucket and
   provider scope. With no eligible alternative, use normal admission on the original connection.
6. **Implemented — UI:** show the global provider warning, live transcript retry/queue rows (including
   while another request is paused), pause notices, and the saved-model resume and terminal Stop
   controls.
