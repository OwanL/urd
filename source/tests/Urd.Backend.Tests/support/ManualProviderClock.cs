using System.Threading.Channels;
using Xunit;
using static Urd.Backend.Tests.Support.TestAsync;

namespace Urd.Backend.Tests.Support;

internal sealed class ManualProviderClock : TimeProvider {
  private readonly Lock gate = new();
  private readonly List<Timer> timers = [];
  private readonly Channel<(Timer Timer, long Deadline)> scheduled = Channel.CreateUnbounded<(Timer, long)>();
  private long ticks, wallOffset;

  public override long TimestampFrequency => TimeSpan.TicksPerSecond;
  public override long GetTimestamp() => Interlocked.Read(ref ticks);
  public override DateTimeOffset GetUtcNow() =>
      DateTimeOffset.UnixEpoch.AddTicks(GetTimestamp() + Interlocked.Read(ref wallOffset));

  internal void MoveWallTime(TimeSpan offset) => Interlocked.Add(ref wallOffset, offset.Ticks);

  public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) {
    var timer = new Timer(this, callback, state);
    timer.Change(dueTime, period);
    return timer;
  }

  internal int PendingTimers {
    get {
      lock (gate)
        return timers.Count;
    }
  }

  internal async Task<TimeSpan> NextDelayAsync(TimeSpan? atMost = null, TimeSpan? atLeast = null) {
    using var deadline = new CancellationTokenSource(TestTimeout);
    while (true) {
      var (timer, scheduledAt) = await scheduled.Reader.ReadAsync(deadline.Token);
      lock (gate) {
        TimeSpan delay = TimeSpan.FromTicks(scheduledAt - ticks);
        if (timer.Deadline == scheduledAt && timers.Contains(timer)
            && (atMost is null || delay <= atMost) && (atLeast is null || delay >= atLeast))
          return delay;
      }
    }
  }

  internal void Advance(TimeSpan elapsed, bool fireTimers = true) {
    List<Timer> due;
    lock (gate) {
      Interlocked.Add(ref ticks, elapsed.Ticks);
      if (!fireTimers) return;
      due = timers.Where(timer => timer.Deadline <= ticks).ToList();
      timers.RemoveAll(timer => timer.Deadline <= ticks);
      foreach (Timer timer in due)
        timer.Reschedule();
    }
    foreach (Timer timer in due)
      timer.Fire();
  }

  private sealed class Timer(ManualProviderClock clock, TimerCallback callback, object? state) : ITimer {
    private TimerCallback? fire = callback;
    private TimeSpan period;
    internal long Deadline { get; private set; }
    internal void Fire() => Volatile.Read(ref fire)?.Invoke(state);

    public bool Change(TimeSpan dueTime, TimeSpan period) {
      lock (clock.gate) {
        if (fire is null) return false;
        this.period = period;
        clock.timers.Remove(this);
        if (dueTime != Timeout.InfiniteTimeSpan)
          Schedule(dueTime);
        return true;
      }
    }

    // Caller holds the gate. Coalesce missed ticks like PeriodicTimer.
    internal void Reschedule() {
      if (period > TimeSpan.Zero)
        Schedule(period);
    }

    private void Schedule(TimeSpan dueTime) {
      Deadline = clock.ticks + dueTime.Ticks;
      clock.timers.Add(this);
      Assert.True(clock.scheduled.Writer.TryWrite((this, Deadline)));
    }

    public void Dispose() {
      Interlocked.Exchange(ref fire, null);
      lock (clock.gate)
        clock.timers.Remove(this);
    }
    public ValueTask DisposeAsync() {
      Dispose();
      return ValueTask.CompletedTask;
    }
  }
}
