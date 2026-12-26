using System.Text.Json;
using System.Text.Json.Serialization;
using Urd.Core.Execution;
using Urd.Core.Sessions;

namespace Urd.Server;

internal sealed class SessionTranscriptCommands(SessionManager sessions) {
  private const int DefaultLast = 20;
  private const int MaximumLast = 60;
  private const int MaximumMessageCharacters = 4_096;
  private const int MaximumToolCharacters = 2_048;
  private const int MaximumToolIdentityCharacters = 256;

  [Command("sessions read", "Read the latest current-history entries chronologically. --last selects 1–60 entries (default 20); text and tool payloads are bounded, with truncation reported.")]
  public async Task<object> Read(Guid id, int last = DefaultLast, CancellationToken cancellationToken = default) {
    if (last is < 1 or > MaximumLast)
      throw new CliException($"--last must be between 1 and {MaximumLast}.");

    PrimarySession session = await sessions.FindPrimaryAsync(id, cancellationToken)
        ?? throw new KeyNotFoundException($"Session '{id}' does not exist.");
    SessionSnapshot snapshot = await session.ReadSnapshotAsync(cancellationToken);
    TranscriptHistoryPage history = await session.Transcript.ReadHistoryAsync(
        new(TranscriptHistoryMode.Latest, snapshot.HistoryRevision), cancellationToken);
    var entries = new List<TranscriptItem>(last);
    var result = new SessionTranscriptReadResult(id, history.HistoryRevision, entries, false, false);
    // Reserve the reply envelope (false is longer than true), then budget each entry once, newest first.
    int remaining = ProfileDiscovery.MaximumResponse - JsonSerializer.SerializeToUtf8Bytes(new { result }, ProfileOperations.Json).Length;
    bool truncated = false;
    foreach (var descriptor in history.Entries.TakeLast(last).Reverse()) {
      TranscriptItem item = await ReadEntryAsync(session.Transcript, descriptor, cancellationToken);
      remaining -= JsonSerializer.SerializeToUtf8Bytes(item, ProfileOperations.Json).Length + (entries.Count == 0 ? 0 : 1);
      if (remaining < 0) {
        truncated = true;
        break;
      }
      entries.Add(item);
      truncated |= item.TextTruncated == true || item.Tool is { Truncated: true };
    }
    entries.Reverse();
    return result with { HasMoreHistory = history.HasBefore || history.Entries.Count > entries.Count, Truncated = truncated };
  }

  private static async Task<TranscriptItem> ReadEntryAsync(SessionTranscript transcript,
      TranscriptEntryDescriptor descriptor, CancellationToken cancellation) {
    if (descriptor.Text is { } facts) {
      MessageContentPage page = await transcript.ReadContentAsync(facts.From, cancellation);
      string text = Limit(page.Text, MaximumMessageCharacters, out bool clipped);
      string role = descriptor switch {
        { AgentQuestion: not null } => "agent",
        { Entry.Kind: TranscriptEntryKind.User } => "human",
        _ => "assistant"
      };
      return new("message", descriptor.CreatedAt, role, text, TextTruncated: page.HasMore || clipped);
    }

    if (descriptor.Tool is not { } tool)
      return new("compaction", descriptor.CreatedAt);

    bool returned = descriptor.Entry.Kind == TranscriptEntryKind.ToolCompletion;
    ToolCallTranscript? payload = await transcript.ReadToolCallTranscriptAsync(descriptor.Entry.HistoryRevision,
        tool.RequestId, tool.CallId, returned, MaximumToolCharacters, cancellation);
    string name = Limit(tool.Name ?? "unknown", MaximumToolIdentityCharacters, out bool nameTruncated);
    string callId = Limit(tool.CallId, MaximumToolIdentityCharacters, out bool callIdTruncated);
    string? arguments = null;
    string? result = null;
    bool argumentsTruncated = false;
    bool resultTruncated = false;
    if (payload is not null) {
      arguments = Limit(payload.Input, MaximumToolCharacters, out bool argumentsClipped);
      argumentsTruncated = payload.InputTruncated || argumentsClipped;
      if (payload.Output is { } output) {
        result = Limit(output, MaximumToolCharacters, out bool resultClipped);
        resultTruncated = payload.OutputTruncated || resultClipped;
      }
    }

    var transcriptTool = new TranscriptTool(name, callId, arguments, result, argumentsTruncated, resultTruncated,
        tool.Started, tool.Interrupted, tool.Outcome, nameTruncated || callIdTruncated);
    return new(returned ? "toolResult" : "toolCall", descriptor.CreatedAt, Tool: transcriptTool);
  }

  private static string Limit(string value, int maximumCharacters, out bool truncated) {
    if (value.Length <= maximumCharacters) {
      truncated = false;
      return value;
    }

    int length = maximumCharacters;
    if (length > 0 && char.IsHighSurrogate(value[length - 1]))
      length--;
    truncated = true;
    return value[..length];
  }

  private sealed record SessionTranscriptReadResult(
      Guid SessionId, long HistoryRevision, IReadOnlyList<TranscriptItem> Entries, bool HasMoreHistory, bool Truncated);

  private sealed record TranscriptItem(
      string Kind,
      DateTimeOffset? CreatedAt,
      [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Role = null,
      [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Text = null,
      [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? TextTruncated = null,
      [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TranscriptTool? Tool = null);

  private sealed record TranscriptTool(
      string Name,
      string CallId,
      [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Arguments,
      [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Result,
      bool ArgumentsTruncated,
      bool ResultTruncated,
      bool Started,
      bool Interrupted,
      ExecutionOutcome? Outcome,
      bool MetadataTruncated) {
    internal bool Truncated => ArgumentsTruncated || ResultTruncated || MetadataTruncated;
  }
}
