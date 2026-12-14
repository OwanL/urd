using Urd.Core.Providers;
using Urd.Core.Sessions;

namespace Urd.Core.Execution;

// Display state, independent of working-time attribution. Subagents use the same observations.
// Provider admission calls this under its own gate; no publications or session callbacks here.
internal sealed class SessionActivityPhase(string initialLabel) {
  private readonly Lock gate = new();
  private string? label = initialLabel;
  private ModelWorkingPhase? modelPhase;
  private ProviderWaitReason? providerWait;
  private DateTimeOffset? retryAt;
  private bool stopping;
  private ActivityPhase? current = new(initialLabel, DateTimeOffset.UtcNow);

  internal ActivityPhase? Read() {
    lock (gate)
      return current;
  }

  internal void SetPhase(string? label) {
    lock (gate) {
      this.label = label;
      modelPhase = null;
      Refresh();
    }
  }

  internal void SetModelPhase(ModelWorkingPhase? phase) {
    lock (gate) {
      label = "Finishing response";
      modelPhase = phase;
      Refresh();
    }
  }

  internal void ObserveModelPhase(ModelWorkingPhase phase) {
    lock (gate) {
      if (modelPhase is null || modelPhase == phase)
        return;
      modelPhase = phase;
      Refresh();
    }
  }

  internal void SetProviderWait(ProviderWaitReason? reason, DateTimeOffset? retryAt) {
    lock (gate) {
      providerWait = reason;
      this.retryAt = retryAt;
      Refresh();
    }
  }

  internal bool WaitingForResponse {
    get {
      lock (gate)
        return !stopping && providerWait is null && modelPhase == ModelWorkingPhase.WaitingForResponse;
    }
  }

  internal void Stop() {
    lock (gate) {
      stopping = true;
      Refresh();
    }
  }

  private void Refresh() {
    string? nextLabel = stopping ? "Stopping" : providerWait switch {
      ProviderWaitReason.RetryDelay => "Waiting to retry",
      ProviderWaitReason.ManualPause => "Paused for provider",
      not null => "Waiting for provider",
      _ => modelPhase switch {
        ModelWorkingPhase.WaitingForResponse => "Waiting for model",
        ModelWorkingPhase.Reasoning => "Reasoning",
        ModelWorkingPhase.Generation => "Generating",
        ModelWorkingPhase.Unclassified => "Receiving model response",
        _ => label
      }
    };
    DateTimeOffset? nextRetry = !stopping && providerWait == ProviderWaitReason.RetryDelay ? retryAt : null;
    if (nextLabel is null)
      current = null;
    else if (current?.Label != nextLabel)
      current = new(nextLabel, DateTimeOffset.UtcNow, nextRetry);
    else if (current.RetryAt != nextRetry)
      current = current with { RetryAt = nextRetry };
  }
}
