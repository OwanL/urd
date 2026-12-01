# Provider resilience and pause/resume

Steps 1–3 are implemented; the remaining steps describe future behavior. The current contracts are
in [providers](../features/providers.md), [execution](execution.md#send-attempt-and-result-recording)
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
  [`SubagentTool`](../../source/backend/harness/tools/runtime/SubagentTool.cs). Stop cancels the
  live tree or a saved provider-paused tree; settled cancellation projects as idle in
  [`SessionStatus.cs`](../../source/backend/harness/sessions/state/SessionStatus.cs).
- Startup recovery in [`UrdStore.cs`](../../source/backend/harness/storage/UrdStore.cs) leaves
  provider-paused trees paused and fails other unfinished work. It records uncertain results for
  started tools rather than replaying them.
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
  execution and are cancellable.
- `ProviderManager.ReadHealth(connectionId)` reports state, down-since (retained through recovery),
  last useful wire progress or completed reply, a scheduled future probe time or `ProbeEligible`, classified
  reason and optional HTTP status, total waiting requests and counts by attributed agent/session ID.
  Health contains no provider error text, is not persisted and is not yet exposed over HTTP.

### Provider pause and future fallback

- One monotonic ten-minute wait deadline per connection starts at the later of the first
  transient failure in the current streak and the latest useful wire progress or reply. Idle time
  before the streak does not spend the window. Useful progress includes Anthropic tool-argument
  deltas even when nothing is displayed; pings and usage-only updates do not count. Progress
  moves the deadline for all current waiters. At expiry only still-queued waiters on the current
  tracker are affected, not admitted requests or work on another connection. A new request can
  still probe when eligible; after an idle, exhausted outage, its first transient failure starts
  a fresh window. `ReadHealth` observes but never authorizes expiry.
- Quota or billing pause comes from the classified inference failure, after retracting provisional
  output and draining the attempt. Neither passage of time nor recovered provider health resumes a
  paused request. Resuming uses the saved model and normal provider admission; it can pause again.
- Never change the model of a running session. At subagent start only, a future step will change
  selection: if the chosen provider is
  down, choose another available model within the enabled buckets. Down providers are avoided in
  this selection; this is not a model switch for an existing child.

## Interrupt, persistence and resume

- Step 4's Interrupt will mean pause, not kill: stop work immediately and mark the whole subagent tree paused.
  There is no separate kill option; shutting down Urd covers it. Record an interrupted in-flight
  tool call as a failure: **interrupted; may or may not have run**. Never automatically run it
  again: even cancellation does not prove that a tool had no effect. The model decides how to
  recover from the recorded result. Preserve completed results and call/result pairing.
- Provider pause checkpoints survive restart; recovery does not start work. A new accepted prompt
  or a Continue command targeting the paused execution on the primary resumes the tree. The
  Continue receipt names the existing execution, and replaying a receipt does not resume a later
  pause. Neither command changes the running model. Children cannot be resumed independently.
  While live, only the affected provider requests park; healthy work can continue. Child reports
  still return to the original pending subagent call and use the normal tool output limit and
  spill behavior. Stop can cancel the saved tree and its queued inputs directly after restart,
  without resuming it. Completed results stay intact and unresolved started calls are marked as
  potentially having had effects. Recovered child admission and start are fenced against Stop
  and shutdown; a recovery or result-save fault cancels and joins the other children.
- Schema 53 persists checkpoints and input-less resume receipts. Startup keeps saved request
  inputs and completed results, retracts unfinished responses, and records uncertainty for
  interrupted tools outside the saved child ownership chain. On cold resume, committed starting
  context is reused; if a prepass was interrupted before commit, use non-model context fallback
  rather than replaying its tools. Live signals only wake requests; SQLite owns the checkpoint
  and the transaction that accepts resume.

## Presentation

- Future UI: show a global provider warning after 30 seconds continuously `Down`. A successful
  probe entering `Recovering` ends that warning even though ramp limits and `DownSince` remain.
  Distinguish a scheduled future probe from an eligible probe and from one already in flight; an
  eligible probe has no countdown. Paused notices remain independent of provider health.
- While retrying, show an in-chat status row, for example: “Waiting on Anthropic: overloaded.
  Retrying (attempt 5, next in 40s). Will pause at 10:51 if it doesn't recover.” Show a paused
  notice row with outage or quota wording when applicable. There is no separate Resume button;
  resume uses the normal chat flow.

## Backend surface

- `SessionSnapshot.pauses` lists notices by provider and reason with affected agent counts; it is
  omitted if empty. Primary notices aggregate the tree, so `paused` does not imply that every
  agent stopped. Session status SSE events carry the same notices (null clears them).
- `unsettledExecutionId` identifies the existing run; `canContinue` allows a primary to resume it
  through Continue. The submitted selection is validated but the run keeps its own selection.
  No new endpoint is required and no UI changes ship in step 3.
- Step 4 still needs a command and reason for user-requested tree interruption. Step 5 still
  needs a policy for when no enabled-bucket model has an available provider.

## Delivery plan

1. **Shipped — Classification and mid-stream retry:** distinguish transient, permanent and quota
   failures; retract failed attempts and retry without executing their tools.
2. **Shipped — Provider health:** shared tracker, cancellable queue, single probe and gradual ramp.
3. **Implemented — Provider pause:** the shared outage deadline and immediate quota/billing pause
   preserve affected work for an explicit resume through the primary.
4. **Interrupt and resume:** pause the whole tree on interrupt, resume it only via the main
   session, and recover paused trees on restart. Builds on the paused state from step 3 and must
   preserve uncertain tool results and pending child reports.
5. **Subagent start fallback:** select an available model from enabled buckets when the initially
   chosen provider is down. Depends on the health tracker in step 2; follows tree recovery in step 4.
6. **UI:** add the global health indicator and chat retry/paused rows. Depends on health and pause
   state from steps 2–4; reflect fallback behavior from step 5.
