namespace Urd.Core.Providers;

// Routes all cancellation origins through one retained callback-drain task.
internal sealed class ProviderCancellation : IDisposable {
  private readonly CancellationTokenSource source = new();
  private readonly object sync = new();
  private readonly CancellationTokenRegistration caller;
  private readonly TimeProvider? clock;
  private readonly ITimer deadline;
  private long? deadlineAt;
  private Task? cancellation;

  internal ProviderCancellation(TimeSpan timeout, CancellationToken callerToken = default)
      : this(timeout, clock: null, callerToken) { }

  internal ProviderCancellation(TimeSpan timeout, TimeProvider? clock, CancellationToken callerToken) {
    this.clock = clock;
    caller = callerToken.UnsafeRegister(static state => ((ProviderCancellation)state!).CancelAsync(), this);
    TimerCallback elapsed = static state => ((ProviderCancellation)state!).CancelIfDue();
    deadline = clock is null ? new Timer(elapsed, this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan)
        : clock.CreateTimer(elapsed, this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    SetDeadline(timeout);
  }

  internal CancellationToken Token => source.Token;
  internal bool IsCancellationRequested => source.IsCancellationRequested;

  internal void SetDeadline(TimeSpan timeout) {
    lock (sync) {
      deadlineAt = timeout == Timeout.InfiniteTimeSpan
          ? null : ReadMilliseconds() + (long)Math.Ceiling(timeout.TotalMilliseconds);
      deadline.Change(timeout, Timeout.InfiniteTimeSpan);
    }
  }

  // Resetting a timer does not revoke a queued callback. Only the current deadline may cancel work.
  private void CancelIfDue() {
    lock (sync) {
      if (deadlineAt is not { } due)
        return;
      long remaining = due - ReadMilliseconds();
      if (remaining > 0) {
        deadline.Change(TimeSpan.FromMilliseconds(remaining), Timeout.InfiniteTimeSpan);
        return;
      }
      _ = CancelAsync();
    }
  }

  private long ReadMilliseconds() => clock is null ? Environment.TickCount64
      : clock.GetElapsedTime(0).Ticks / TimeSpan.TicksPerMillisecond;

  internal Task CancelAsync() {
    lock (sync)
      return cancellation ??= source.CancelAsync();
  }

  // The operation owner awaits CancelAsync before disposing or relinquishing ownership.
  public void Dispose() {
    lock (sync) {
      deadlineAt = null;
      deadline.Dispose();
    }
    caller.Dispose();
    source.Dispose();
  }
}
