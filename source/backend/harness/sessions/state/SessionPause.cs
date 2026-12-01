namespace Urd.Core.Sessions;

public enum PauseReason { Outage = 1, Quota = 2, Interrupted = 3 }

public sealed record SessionPause(PauseReason Reason, Guid? ProviderId, string? ProviderName, int AgentCount);

internal sealed record PauseCause(PauseReason Reason, Guid ProviderId, string ProviderName, Func<bool> IsCurrentBinding);
