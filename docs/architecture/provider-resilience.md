# Provider resilience and pause/resume

Steps 1–2 are shipped; the remaining steps describe agreed future behavior. The current contracts are
in [providers](../features/providers.md), [execution](execution.md#send-attempt-and-result-recording)
and [sessions](sessions.md#stop-recovery-and-shutdown). The design is for one server process on
one machine, not distributed coordination.

## Today

- [`ProviderOperationException.cs`](../../source/backend/harness/providers/ProviderOperationException.cs)
  classifies inference failures. [`ProviderRequests.cs`](../../source/backend/harness/providers/ProviderRequests.cs)
  retries transient failures on the same model, including dropped streams. A retry retracts the
  failed attempt's provisional response before sending again. The
  [`ProviderAdmissionBudget`](../../source/backend/harness/providers/ProviderAdmissionBudget.cs)
  bounds admission to five minutes per logical request from its first transient failure or first
  shared-queue wait; the shared tracker schedules retries. Quota and billing still fail without retry.
- A child failure becomes tool error text through
  [`SubagentRuns`](../../source/backend/harness/sessions/agents/SubagentRuns.cs) and
  [`SubagentTool`](../../source/backend/harness/tools/runtime/SubagentTool.cs). Stop cancels the
  whole tree; settled cancellation projects as idle in
  [`SessionStatus.cs`](../../source/backend/harness/sessions/state/SessionStatus.cs).
- Startup recovery in [`UrdStore.cs`](../../source/backend/harness/storage/UrdStore.cs) fails
  unfinished work and records uncertain results for started tools rather than replaying them.
  [`ModelSelector`](../../source/backend/harness/providers/ModelSelector.cs) chooses randomly
  within a bucket. `ProviderManager`, `ModelSelector` and `SessionManager` are shared by the
  server process in [`Program.cs`](../../source/hosting/server/Program.cs).

## Provider requests and health

- Treat 5xx (including 529 overload), ordinary 429 rate limits, timeouts, connection resets and
  dropped streams as transient. Authentication, invalid requests and content-policy errors are
  permanent; context-length errors retain the existing compaction path. Quota and billing errors
  do not retry as ordinary rate limits. Step 3 will make them pause instead of failing.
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
  execution and are cancellable. The five-minute request bound still applies to admission, not
  active streams; exhausting it still fails the request, not pauses it.
- `ProviderManager.ReadHealth(connectionId)` reports state, down-since (retained through recovery),
  last useful wire progress or completed reply, earliest next probe when scheduled, classified
  reason and optional HTTP status, total waiting requests and counts by attributed agent/session ID.
  Health contains no provider error text, is not persisted and is not yet exposed over HTTP.

### Future provider pause and fallback

- Use one ten-minute clock per provider, measured from its last useful reply or stream progress,
  not a separate clock per agent. When it expires during an outage, pause all sessions and agents
  waiting on that provider rather than failing them. Work on healthy providers continues. Quota or
  billing errors pause affected work immediately and visibly. Recovery of provider health does not
  automatically resume paused work; the user can resume after waiting or fixing the issue.
- Never change the model of a running session. At subagent start only, if the chosen provider is
  down, choose another available model within the enabled buckets. Down providers are avoided in
  this selection; this is not a model switch for an existing child.

## Interrupt, persistence and resume

- Interrupt means pause, not kill: stop work immediately and mark the whole subagent tree paused.
  There is no separate kill option; shutting down Urd covers it. Record an interrupted in-flight
  tool call as a failure: **interrupted; may or may not have run**. Never automatically run it
  again: even cancellation does not prove that a tool had no effect. The model decides how to
  recover from the recorded result. Preserve completed results and call/result pairing.
- Paused work must be durable and resumable. On restart, leave interrupted trees paused rather than
  failed; do not resume them automatically. The user resumes only the main session, through the
  normal chat flow. Resuming it resumes the whole tree; children cannot be resumed independently.
  Children continue from saved history and interruption results, and their reports return to the
  parent's pending subagent call. A provider pause can affect only the agents waiting on that
  provider while other agents keep working; it must still be possible to resume affected children
  through their main session, without exposing a provider failure as a report to their parent.

## Presentation

- Show one app-wide provider-health warning icon beside the global controls at the top right only
  after 30 seconds of continuous failure. Its popover lists each unhealthy provider, reason,
  down-since time, next retry, and affected sessions with agent counts.
- While retrying, show an in-chat status row, for example: “Waiting on Anthropic: overloaded.
  Retrying (attempt 5, next in 40s). Will pause at 10:51 if it doesn't recover.” Show a paused
  notice row with outage or quota wording when applicable. There is no separate Resume button;
  resume uses the normal chat flow.

## Open questions

- How is resume triggered through normal chat flow, including when healthy agents are still working?
- How is a partially or wholly paused tree represented in `SessionStatus` and to multiple clients?
- What happens to children interrupted or paused mid-compaction, including their saved context?
- How should the provider clock be initialized before its first useful reply, and how should
  concurrent progress and intermittent failures affect its deadline and the 30-second indicator?
- What selection and waiting behavior applies when no enabled-bucket model has an available provider?

## Delivery plan

1. **Shipped — Classification and mid-stream retry:** distinguish transient, permanent and quota
   failures; retract failed attempts and retry without executing their tools.
2. **Shipped — Provider health:** shared tracker, cancellable queue, single probe and gradual ramp.
   The five-minute request admission bound remains until step 3.
3. **Provider pause:** add the ten-minute provider deadline and immediate quota pause as a
   recoverable paused state. Builds on steps 1–2. Step 3 notes:
   - `ReadHealth` is a display snapshot; it must not authorize a pause.
   - Replace the five-minute outage-wait failure path with a monotonic, per-connection deadline.
     Apply it only to waits still owned by the affected executions, not to work that has since left
     the queue or changed provider bindings.
   - Handle quota and billing at the classified request failure, not through health polling.
   - For step 6, distinguish an eligible probe from a scheduled retry and define whether recovery
     ends the 30-second warning.
4. **Interrupt and resume:** pause the whole tree on interrupt, resume it only via the main
   session, and recover paused trees on restart. Builds on the paused state from step 3 and must
   preserve uncertain tool results and pending child reports.
5. **Subagent start fallback:** select an available model from enabled buckets when the initially
   chosen provider is down. Depends on the health tracker in step 2; follows tree recovery in step 4.
6. **UI:** add the global health indicator and chat retry/paused rows. Depends on health and pause
   state from steps 2–4; reflect fallback behavior from step 5.
