using System.Text.Json.Serialization;

namespace Urd.Core.Sessions;

// Known elapsed working time and one optional live interval, independently of execution status.
public sealed record SessionWorkingTime(long CompletedMilliseconds, DateTimeOffset? StartedAt,
    bool HasUnknownDuration = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SessionWorkingTimeBreakdown? Breakdown = null);

// Closed buckets partition CompletedMilliseconds. Active, when present, uses the same anchor as StartedAt.
public sealed record SessionWorkingTimeBreakdown(IReadOnlyList<SessionWorkingTimeBucket> Completed,
    SessionWorkingTimeActive? Active);

public enum SessionWorkingTimeCategory { Model, Tools, BackgroundWait, RetryWait, Other, Unattributed }

// Kind records a measured phase or tool kind within a category. Missing detail isn't inferred.
// Overlap denotes one shared interval, not an extra duration to add to its individual call kinds.
public sealed record SessionWorkingTimeBucket(SessionWorkingTimeCategory Category,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Kind,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Overlap, long Milliseconds);

public sealed record SessionWorkingTimeActive(SessionWorkingTimeCategory Category,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Kind,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Overlap, DateTimeOffset StartedAt);
