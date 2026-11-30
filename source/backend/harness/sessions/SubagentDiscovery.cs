using Urd.Core.Preferences;

namespace Urd.Core.Sessions;

public sealed record SubagentDiscovery(Guid Id, Guid ParentId, string Title, bool TitlePending,
    string? ModelId, long? ElapsedMilliseconds, bool DurationIncomplete, SubagentCostAmount OwnCost, ModelBucket Bucket);
