using Urd.Core.Sessions;

namespace Urd.Core.Context;

// Saves one category's pruning status as it starts, settles or is cancelled.
internal sealed class PruningProgress(
    SavePruningProgress save, string category, int protectedCount,
    IReadOnlyList<PrepassResource> candidates, string? indexWarning) {
  private readonly int total = checked(candidates.Count + protectedCount);

  internal Task SaveRunningAsync() => SaveAsync("running", total, indexWarning);

  internal Task SaveCancelledAsync() => SaveAsync("cancelled", protectedCount, indexWarning);

  internal Task SaveCompletedAsync(IReadOnlyList<string> retainedIds) =>
      SaveAsync("completed", Retained(retainedIds), indexWarning, retainedIds);

  // Returns the saved error: any warnings, then the failure, then what was retained instead.
  internal async Task<string> SaveFallbackAsync(Exception failure, string retainedSummary, IReadOnlyList<string> retainedIds) {
    string failureSentence = failure.Message.EndsWith('.') ? failure.Message : $"{failure.Message}.";
    string error = JoinSentences(indexWarning, failureSentence, retainedSummary)!;
    await SaveAsync("fallback", Retained(retainedIds), error, retainedIds);
    return error;
  }

  private Task SaveAsync(string state, int retained, string? error, IReadOnlyList<string>? retainedIds = null) =>
      save(new(category, state, total, retained, error), candidates, retainedIds);

  private int Retained(IReadOnlyList<string> retainedIds) => checked(retainedIds.Count + protectedCount);

  private static string? JoinSentences(params string?[] sentences) =>
      sentences.Any(sentence => sentence is not null) ? string.Join(' ', sentences.OfType<string>()) : null;
}
