namespace Urd.Core.Providers;

// Read-only progress for one manager-owned model catalog refresh.
public sealed record ProviderModelRefreshOperation(
    Guid OperationId, Guid ConnectionId, ProviderModelRefreshStatus Status, string? Reason = null);

public enum ProviderModelRefreshStatus { Running, Completed, Failed }
