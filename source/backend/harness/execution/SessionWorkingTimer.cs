using System.Diagnostics;
using Urd.Core.Providers;
using Urd.Core.Sessions;

namespace Urd.Core.Execution;

// Measures one driver, independent of wall-clock changes and sibling executions.
// The change hint must not block or take another gate; tool and provider callbacks update here.
internal sealed class SessionWorkingTimer(TimeProvider clock, Action? hintChanged = null) {
  private static readonly Bucket Other = new(SessionWorkingTimeCategory.Other);
  private readonly Lock gate = new();
  private readonly Dictionary<Bucket, long> completed = [];
  private readonly Dictionary<(Guid Request, string Call), string?> foreground = [];
  private readonly Dictionary<(Guid Request, string Call), string?> background = [];
  private ModelWorkingPhase? modelPhase;
  private ProviderWaitReason? providerWait;
  private ParkKind parked;
  private Bucket? current;
  private DateTimeOffset startedAt;
  private long startTimestamp;
  private long completedMilliseconds;
  private long remainderTicks;
  private bool running;

  internal void Start() {
    lock (gate) {
      running = true;
      Refresh();
    }
  }

  internal void SetModelPhase(ModelWorkingPhase? phase) {
    lock (gate) {
      if (modelPhase == phase)
        return;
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

  internal void SetProviderWait(ProviderWaitReason? reason) {
    lock (gate) {
      providerWait = reason;
      Refresh();
    }
  }

  internal void Park(bool waitsForBackground) {
    lock (gate) {
      parked = waitsForBackground ? ParkKind.Background : ParkKind.TitleOnly;
      Refresh();
    }
  }

  internal void Wake() {
    lock (gate) {
      parked = ParkKind.None;
      Refresh();
    }
  }

  internal bool HasBackgroundTools {
    get {
      lock (gate)
        return background.Count != 0;
    }
  }

  internal void StartForeground(Guid request, string call, string kind) {
    lock (gate) {
      foreground.Add((request, call), kind);
      Refresh();
    }
  }

  internal void SetUserWait(Guid request, string call, bool waiting) {
    lock (gate) {
      var key = (request, call);
      // A suspended direct question remains owned but is not an eligible blocking tool.
      if (foreground.ContainsKey(key))
        foreground[key] = waiting ? null : "ask_user";
      else if (background.ContainsKey(key))
        background[key] = waiting ? null : "ask_user";
      else
        return;
      Refresh();
    }
  }

  internal void FinishForeground(Guid request, string call) {
    lock (gate) {
      foreground.Remove((request, call));
      Refresh();
    }
  }

  internal void StartBackground(Guid request, string call, string kind) {
    lock (gate) {
      background.Add((request, call), kind);
      Refresh();
    }
  }

  internal void FinishBackground(Guid request, string call) {
    lock (gate) {
      background.Remove((request, call));
      Refresh();
    }
  }

  internal WorkingTimeCheckpoint Finish() {
    lock (gate) {
      running = false;
      Refresh();
      return new(completedMilliseconds, ReadBuckets());
    }
  }

  // Samples the live interval without closing it or changing the durable checkpoint.
  internal WorkingTimeCheckpoint Sample() {
    lock (gate) {
      long elapsed = ReadCurrentMilliseconds(clock.GetTimestamp(), out _);
      var buckets = ReadBuckets().AsEnumerable();
      if (current is { } bucket && elapsed > 0)
        buckets = buckets.Append(bucket.Complete(elapsed));
      return new(completedMilliseconds + elapsed, buckets.ToArray());
    }
  }

  internal SessionMetricsTime OverlayMetrics(SessionMetricsTime saved) {
    lock (gate)
      return saved with {
        CompletedMilliseconds = saved.CompletedMilliseconds + completedMilliseconds,
        StartedAt = current is null ? null : startedAt
      };
  }

  internal SessionWorkingTime Overlay(SessionWorkingTime? saved) {
    lock (gate) {
      SessionWorkingTimeActive? active = current is { } bucket
          ? new(bucket.Category, bucket.Kind, bucket.Overlap, startedAt) : null;
      IReadOnlyList<SessionWorkingTimeBucket> prior = saved?.Breakdown?.Completed ?? [];
      IEnumerable<SessionWorkingTimeBucket> combined = prior.Concat(ReadBuckets());
      // A legacy-only aggregate is still known elapsed time, even though its categories were not measured.
      if (saved is { Breakdown: null, CompletedMilliseconds: > 0 })
        combined = combined.Append(new(SessionWorkingTimeCategory.Unattributed, null, null, saved.CompletedMilliseconds));
      var buckets = combined.GroupBy(item => new Bucket(item.Category, item.Kind, item.Overlap))
          .Select(group => group.Key.Complete(group.Sum(item => item.Milliseconds))).ToArray();
      return new((saved?.CompletedMilliseconds ?? 0) + completedMilliseconds, active?.StartedAt,
          saved?.HasUnknownDuration == true, new(buckets, active));
    }
  }

  private SessionWorkingTimeBucket[] ReadBuckets() => completed.Select(item => item.Key.Complete(item.Value)).ToArray();

  private void Refresh() {
    Bucket? next = running ? ReadCurrentBucket() : null;
    if (current == next)
      return;
    long timestamp = clock.GetTimestamp();
    if (current is { } prior) {
      // Carry sub-millisecond time across segment boundaries so rounding cannot lose many short phases.
      long milliseconds = ReadCurrentMilliseconds(timestamp, out remainderTicks);
      if (milliseconds > 0) {
        completed[prior] = completed.GetValueOrDefault(prior) + milliseconds;
        completedMilliseconds += milliseconds;
      }
    }
    current = next;
    startTimestamp = timestamp;
    if (next is not null)
      startedAt = clock.GetUtcNow();
    hintChanged?.Invoke();
  }

  private long ReadCurrentMilliseconds(long timestamp, out long remainder) {
    long ticks = current is null ? 0 : clock.GetElapsedTime(startTimestamp, timestamp).Ticks + remainderTicks;
    return Math.DivRem(ticks, TimeSpan.TicksPerMillisecond, out remainder);
  }

  private Bucket? ReadCurrentBucket() {
    if (modelPhase is { } phase)
      return ReadModelBucket(phase, providerWait);
    if (parked == ParkKind.TitleOnly)
      return null;
    if (parked == ParkKind.Background)
      return ReadToolBucket(background.Values, SessionWorkingTimeCategory.BackgroundWait);
    return foreground.Count == 0 ? Other : ReadToolBucket(foreground.Values, SessionWorkingTimeCategory.Tools);
  }

  private static Bucket? ReadToolBucket(IEnumerable<string?> tools, SessionWorkingTimeCategory category) {
    string? kind = null;
    foreach (string? tool in tools) {
      if (tool is null)
        continue;
      if (kind is not null)
        return new(category, Overlap: true);
      kind = tool;
    }
    return kind is null ? null : new(category, kind);
  }

  private static Bucket? ReadModelBucket(ModelWorkingPhase phase, ProviderWaitReason? wait) => wait switch {
    ProviderWaitReason.ManualPause => null,
    ProviderWaitReason.RetryDelay => new(SessionWorkingTimeCategory.RetryWait, "retryDelay"),
    ProviderWaitReason.ProbeInFlight => new(SessionWorkingTimeCategory.RetryWait, "probeInFlight"),
    ProviderWaitReason.RecoveryCapacity => new(SessionWorkingTimeCategory.RetryWait, "recoveryCapacity"),
    _ => new(SessionWorkingTimeCategory.Model, phase switch {
      ModelWorkingPhase.WaitingForResponse => "waitingForResponse",
      ModelWorkingPhase.Reasoning => "reasoning",
      ModelWorkingPhase.Generation => "generation",
      ModelWorkingPhase.Unclassified => "toolCallsAndData",
      ModelWorkingPhase.Compaction => "historyCompaction",
      _ => throw new UnreachableException()
    })
  };

  private enum ParkKind { None, Background, TitleOnly }

  private readonly record struct Bucket(SessionWorkingTimeCategory Category, string? Kind = null, bool? Overlap = null) {
    internal SessionWorkingTimeBucket Complete(long milliseconds) => new(Category, Kind, Overlap, milliseconds);
  }
}
