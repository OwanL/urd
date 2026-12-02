using Microsoft.Extensions.AI;
using Urd.Core.Execution;
using Urd.Core.Providers;
using Urd.Core.Sessions;

namespace Urd.Core.Usage;

public sealed record UsageContext(Guid? SessionId, Guid? ExecutionId, string Purpose) {
  public const string PropertyName = "urd.usage_context";
  public const string DefaultPurpose = "model";

  internal Func<PauseCause, string, CancellationToken, Task>? WaitForResume { get; init; }
  internal Action<ProviderWaitReason?, DateTimeOffset?>? ObserveProviderWait { get; init; }

  internal static UsageContext? Read(ChatOptions options) =>
      options.AdditionalProperties?.TryGetValue(PropertyName, out object? value) == true ? value as UsageContext : null;

  internal (PromptCacheMonitor Monitor, ContextStamp Stamp)? PromptCache { get; init; }
}
