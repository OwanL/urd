using System.Text.Json.Serialization;
using Urd.Core.Preferences;
using Urd.Core.Tools;
using Urd.Core.ToolCallDisplay;
using Urd.Core.TranscriptProjection;

namespace Urd.Core.Sessions;

// A retained call gets the same model, duration and ledger facts without reopening the child.
public sealed record SubagentCall(Guid Id, Guid ParentId, string Title, bool TitlePending, bool Live,
    string? ModelId, DateTimeOffset? StartedAt, long? ElapsedMilliseconds, bool DurationIncomplete, SubagentCost Cost,
    ModelBucket? Bucket = null, SessionContextUsage? ContextUsage = null, int? ContextWindow = null,
    bool WaitingForBackgroundTools = false, BackgroundToolActivity? BackgroundTools = null,
    SubagentActivityValue? Activity = null) {
  public long? PriorElapsedMilliseconds { get; init; }

  [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  public string? PhaseLabel { get; init; }
}

public sealed record SubagentActivityValue(string Kind, string Text, string? ToolName = null, ToolCallLabel? ToolLabel = null) {
  internal Lazy<TranscriptMarkdownBlock?>? MarkdownPreview { get; init; }

  [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  public TranscriptMarkdownBlock? Markdown => MarkdownPreview?.Value;
}

internal sealed record StoredSubagentCall(SubagentCall Call, Guid? ActiveExecutionId, long HistoryRevision);

public sealed record SubagentCost(SubagentCostAmount Own, SubagentCostAmount Descendants,
    SubagentCostAmount Total, bool HasDescendants);

public sealed record SubagentCostAmount(decimal? Usd, bool Partial);
