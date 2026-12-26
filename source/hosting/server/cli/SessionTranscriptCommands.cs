using System.Buffers.Text;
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
  private const int CursorBudget = 256; // Base64url of two GUIDs, an entry kind and a revision.

  [Command("sessions read", "Read messages and tools chronologically. --last selects 1–60 entries (default 20). Pass nextCursor as --cursor for older entries. Truncation is reported.")]
  public async Task<object> Read(Guid id, int last = DefaultLast, string? cursor = null, CancellationToken cancellationToken = default) {
    if (last is < 1 or > MaximumLast)
      throw new CliException($"--last must be between 1 and {MaximumLast}.");

    PrimarySession session = await sessions.FindPrimaryAsync(id, cancellationToken)
        ?? throw new KeyNotFoundException($"Session '{id}' does not exist.");
    TranscriptHistoryQuery query;
    LastSettlement? settlement = null;
    if (cursor is null) {
      SessionSnapshot snapshot = await session.ReadSnapshotAsync(cancellationToken);
      query = new(TranscriptHistoryMode.Latest, snapshot.HistoryRevision);
      // A turn can fail before it creates a transcript entry. Don't expose raw provider errors.
      if (snapshot.LastSettlement is { } lastRun)
        settlement = new(lastRun.ExecutionId, lastRun.Outcome);
    } else {
      query = Before(cursor);
    }
    TranscriptHistoryPage history = await session.Transcript.ReadHistoryAsync(query, cancellationToken);
    var entries = new List<TranscriptItem>(last);
    var result = new SessionTranscriptReadResult(id, history.HistoryRevision, entries, false, false, null, settlement);
    // Reserve the reply envelope (false is longer than true), then budget each entry once, newest first.
    int remaining = ProfileDiscovery.MaximumResponse - CursorBudget
        - JsonSerializer.SerializeToUtf8Bytes(new { result }, ProfileOperations.Json).Length;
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
    bool more = history.HasBefore || history.Entries.Count > entries.Count;
    // Anchor on the oldest entry actually returned, not the start of the storage page.
    string? next = more && entries.Count > 0
        ? Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(history.Entries[^entries.Count].Entry, ProfileOperations.Json))
        : null;
    return result with { HasMoreHistory = more, Truncated = truncated, NextCursor = next };
  }

  private static TranscriptHistoryQuery Before(string cursor) {
    const string invalid = "Use nextCursor from a previous read of this chat.";
    if (cursor.Length > CursorBudget)
      throw new CliException(invalid);
    try {
      byte[] json = Base64Url.DecodeFromChars(cursor);
      var anchor = JsonSerializer.Deserialize<TranscriptEntryRef>(json, ProfileOperations.Json) ?? throw new CliException(invalid);
      return new(TranscriptHistoryMode.Before, anchor.HistoryRevision, anchor);
    } catch (Exception error) when (error is FormatException or JsonException) {
      throw new CliException(invalid);
    }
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
      Guid SessionId, long HistoryRevision, IReadOnlyList<TranscriptItem> Entries, bool HasMoreHistory, bool Truncated,
      string? NextCursor,
      [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] LastSettlement? LastSettlement);

  private sealed record LastSettlement(Guid ExecutionId, ExecutionOutcome Outcome);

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
