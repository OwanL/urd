namespace Urd.Core.Tools;

// Never queue a search behind the free quota. Only a new query can check recovery.
internal sealed class WebSearchCooldown(TimeProvider clock) {
  private static readonly int[] delaysInMinutes = [1, 5, 15, 60];
  private readonly Lock gate = new();
  private int level;
  private long started;
  private TimeSpan delay;
  private bool checking;

  internal async Task<WebSearchSourceResult> SearchAsync(
      Func<string, CancellationToken, Task<WebSearchSourceResult>> search, string query, CancellationToken cancellation) {
    cancellation.ThrowIfCancellationRequested();
    bool probe;
    lock (gate) {
      probe = level > 0;
      if (probe) {
        if (checking)
          return new(WebSearchStatus.RateLimited, [], "skipped; another search is checking recovery.");
        if (Remaining() > TimeSpan.Zero)
          return new(WebSearchStatus.RateLimited, [], $"skipped; {PauseMessage()}");
        checking = true;
      }
    }

    try {
      var result = await search(query, cancellation).ConfigureAwait(false);
      lock (gate) {
        if (result.Status == WebSearchStatus.RateLimited) {
          Pause(result.RetryAfter, probe);
          return result with { Message = PauseMessage() };
        }
        // A late completion from before the limit cannot release the pause.
        if (probe && result.Status == WebSearchStatus.Completed && Remaining() <= TimeSpan.Zero)
          level = 0;
      }
      return result;
    } finally {
      if (probe) {
        lock (gate)
          checking = false;
      }
    }
  }

  // A burst counts as one limit. A longer server deadline still takes precedence.
  private void Pause(TimeSpan? retryAfter, bool probe) {
    if (level == 0 || probe) {
      level = Math.Min(level + 1, delaysInMinutes.Length);
      if (retryAfter is null || retryAfter <= TimeSpan.Zero)
        retryAfter = TimeSpan.FromMinutes(delaysInMinutes[level - 1]);
    }
    if (retryAfter is { } wait && wait > Remaining()) {
      started = clock.GetTimestamp();
      delay = wait;
    }
  }

  private TimeSpan Remaining() => delay - clock.GetElapsedTime(started);
  private string PauseMessage() => $"You.com paused for {Math.Max(1, Math.Ceiling(Remaining().TotalSeconds))}s.";
}
