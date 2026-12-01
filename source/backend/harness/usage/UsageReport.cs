using Microsoft.Extensions.AI;

namespace Urd.Core.Usage;

// Native adapters know whether counts replace earlier reports and whether output is final.
internal readonly record struct UsageReport(bool IsSnapshot, bool IsFinal) {
  private const string Property = "urd.usage_report";

  internal static ChatResponseUpdate Snapshot(ChatResponseUpdate update, bool final) => Mark(update, new(true, final));
  internal static ChatResponseUpdate Delta(ChatResponseUpdate update, bool final) => Mark(update, new(false, final));

  internal static UsageReport? Read(ChatResponseUpdate update) =>
      update.AdditionalProperties?.TryGetValue(Property, out object? value) == true && value is UsageReport report ? report : null;

  private static ChatResponseUpdate Mark(ChatResponseUpdate update, UsageReport report) {
    (update.AdditionalProperties ??= [])[Property] = report;
    return update;
  }
}
