# Provider resilience and pause/resume

Step 1 is shipped; the remaining steps describe agreed future behavior. The current contracts are
in [providers](../features/providers.md), [execution](execution.md#send-attempt-and-result-recording)
and [sessions](sessions.md#stop-recovery-and-shutdown). The design is for one server process on
one machine, not distributed coordination.

## Today

- [`ProviderOperationException.cs`](../../source/backend/harness/providers/ProviderOperationException.cs)
  classifies inference failures. [`ProviderRequests.cs`](../../source/backend/harness/providers/ProviderRequests.cs)
  retries transient failures on the same model, including dropped streams. A retry retracts the
  failed attempt's provisional response before sending again. The wait window is five minutes
  per logical request from the first transient failure; quota and billing still fail without retry.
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
  Honor `Retry-After`.
- Track health once per provider for the server process. Repeated failures move a provider from
  healthy to down. While down, queue requests instead of failing them; allow only one probe request
  at a time, with exponential backoff and jitter. A successful probe starts a gradual concurrency
  ramp (1, 2, 4, …), not a release of the entire queue. A renewed failure returns to the down
  behavior. A waiting child remains running from its parent's perspective; provider failures do
  not become child tool errors for the parent.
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

- What failure threshold marks a provider down, and what timing governs the concurrency ramp?
- How is resume triggered through normal chat flow, including when healthy agents are still working?
- How is a partially or wholly paused tree represented in `SessionStatus` and to multiple clients?
- What happens to children interrupted or paused mid-compaction, including their saved context?
- How should the provider clock be initialized before its first useful reply, and how should
  concurrent progress and intermittent failures affect its deadline and the 30-second indicator?
- What selection and waiting behavior applies when no enabled-bucket model has an available provider?

## Delivery plan

1. **Shipped — Classification and mid-stream retry:** distinguish transient, permanent and quota
   failures; retract failed attempts and retry without executing their tools.
2. **Provider health:** add the shared tracker, queue, single probe and gradual ramp. Builds on
   classification and retry in step 1.
3. **Provider pause:** add the ten-minute provider deadline and immediate quota pause as a
   recoverable paused state. Builds on steps 1–2.
4. **Interrupt and resume:** pause the whole tree on interrupt, resume it only via the main
   session, and recover paused trees on restart. Builds on the paused state from step 3 and must
   preserve uncertain tool results and pending child reports.
5. **Subagent start fallback:** select an available model from enabled buckets when the initially
   chosen provider is down. Depends on the health tracker in step 2; follows tree recovery in step 4.
6. **UI:** add the global health indicator and chat retry/paused rows. Depends on health and pause
   state from steps 2–4; reflect fallback behavior from step 5.
