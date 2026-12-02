using System.Text.Json.Serialization;

namespace Urd.Core.Sessions;

// Display-only snapshot of live work. AdditionalCount counts calls or child branches omitted here.
public sealed record ActivityNode(Guid SessionId, Guid ExecutionId, ActivityPhase? Phase, IReadOnlyList<ActivityCall> Calls,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Title = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? AdditionalCount = null);

public sealed record ActivityPhase(string Label, DateTimeOffset StartedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? RetryAt = null);

public sealed record ActivityCall(Guid RequestId, string CallId, string Name,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Label,
    DateTimeOffset StartedAt, bool IsBackground, bool Stopping, ActivityNode? Agent = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? CanCancel = null);
