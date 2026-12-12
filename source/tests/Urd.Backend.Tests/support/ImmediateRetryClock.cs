using System.Collections.Concurrent;

namespace Urd.Backend.Tests.Support;

// Run retries immediately while accounting for their elapsed time in the retry budget.
internal sealed class ImmediateRetryClock : TimeProvider {
  internal ConcurrentQueue<TimeSpan> Delays { get; } = new();
  private long ticks;
  public override long TimestampFrequency => TimeSpan.TicksPerSecond;
  public override long GetTimestamp() => Interlocked.Read(ref ticks);

  public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) {
    Delays.Enqueue(dueTime);
    return base.CreateTimer(_ => {
      Interlocked.Add(ref ticks, dueTime.Ticks);
      callback(state);
    }, null, TimeSpan.Zero, period);
  }
}
