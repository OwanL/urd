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

    WebSearchSourceResult? result = null;
    try {
      result = await search(query, cancellation).ConfigureAwait(false);
      if (result.Status != WebSearchStatus.RateLimited)
        return result;
      lock (gate) {
        Pause(result.RetryAfter, probe);
        return result with { Message = PauseMessage() };
      }
    } finally {
      if (probe)
        FinishCheck(result?.Status, cancellation.IsCancellationRequested);
    }
  }

  private void FinishCheck(WebSearchStatus? status, bool cancelled) {
    lock (gate) {
      checking = false;
      if (cancelled || status == WebSearchStatus.RateLimited)
        return;
      if (status == WebSearchStatus.Completed) {
        // An earlier request may have extended Retry-After during this check.
        if (Remaining() <= TimeSpan.Zero)
          level = 0;
      } else {
        // An outage isn't evidence of another quota limit.
        ExtendPause(TimeSpan.FromMinutes(1));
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
    if (retryAfter is { } wait)
      ExtendPause(wait);
  }

  private void ExtendPause(TimeSpan wait) {
    if (wait > Remaining()) {
      started = clock.GetTimestamp();
      delay = wait;
    }
  }

  private TimeSpan Remaining() => delay - clock.GetElapsedTime(started);
  private string PauseMessage() => $"You.com paused for {Math.Max(1, Math.Ceiling(Remaining().TotalSeconds))}s.";
}
