using System.Threading.Channels;
using Xunit;
using static Urd.Backend.Tests.Support.TestAsync;

namespace Urd.Backend.Tests.Support;

internal sealed class ManualProviderClock : TimeProvider {
  private readonly Lock gate = new();
  private readonly List<Timer> timers = [];
  private readonly Channel<Timer> scheduled = Channel.CreateUnbounded<Timer>();
  private long ticks, wallOffset;

  public override long TimestampFrequency => TimeSpan.TicksPerSecond;
  public override long GetTimestamp() => Interlocked.Read(ref ticks);
  public override DateTimeOffset GetUtcNow() =>
      DateTimeOffset.UnixEpoch.AddTicks(GetTimestamp() + Interlocked.Read(ref wallOffset));

  internal void MoveWallTime(TimeSpan offset) => Interlocked.Add(ref wallOffset, offset.Ticks);

  public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) {
    Assert.Equal(Timeout.InfiniteTimeSpan, period);
    lock (gate) {
      var timer = new Timer(this, callback, state, ticks + dueTime.Ticks);
      timers.Add(timer);
      Assert.True(scheduled.Writer.TryWrite(timer));
      return timer;
    }
  }

  internal async Task<TimeSpan> NextDelayAsync(TimeSpan? atMost = null) {
    using var deadline = new CancellationTokenSource(TestTimeout);
    while (true) {
      Timer timer = await scheduled.Reader.ReadAsync(deadline.Token);
      lock (gate) {
        TimeSpan delay = TimeSpan.FromTicks(timer.Deadline - ticks);
        if (timers.Contains(timer) && (atMost is null || delay <= atMost))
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
    }
    foreach (Timer timer in due)
      timer.Fire();
  }

  private sealed class Timer(ManualProviderClock clock, TimerCallback callback, object? state, long deadline) : ITimer {
    private TimerCallback? pending = callback;
    internal long Deadline { get; } = deadline;
    internal void Fire() => Interlocked.Exchange(ref pending, null)?.Invoke(state);
    public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
    public void Dispose() {
      Interlocked.Exchange(ref pending, null);
      lock (clock.gate)
        clock.timers.Remove(this);
    }
    public ValueTask DisposeAsync() {
      Dispose();
      return ValueTask.CompletedTask;
    }
  }
}
