using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.AI;
using Urd.Core.Compaction;
using Urd.Core.MarkdownRendering;
using Urd.Core.Storage;
using Urd.Core.Concurrency;
using Urd.Core.TranscriptProjection;

namespace Urd.Core.Sessions;

// Bounded transcript reads share a live session's lock, or read storage directly for a finished child.
public sealed class SessionTranscript {
  private readonly Guid sessionId;
  private readonly UrdStore store;
  private readonly AsyncLock? sessionLock;

  internal SessionTranscript(Guid sessionId, UrdStore store, AsyncLock? sessionLock = null) {
    this.sessionId = sessionId;
    this.store = store;
    this.sessionLock = sessionLock;
  }

  public Task<MessageContentPage> ReadContentAsync(
      MessageContentCursor cursor, CancellationToken cancellation = default) =>
      ReadContentAsync(cursor, forEdit: false, cancellation);

  internal Task<MessageContentPage> ReadContentAsync(
      MessageContentCursor cursor, bool forEdit, CancellationToken cancellation) =>
      ReadUnderLockAsync(() => store.Content.Read(sessionId, cursor, forEdit), cancellation);

  internal Task<DataContent?> ReadUserImageAsync(Guid imageId, CancellationToken cancellation = default) =>
      ReadUnderLockAsync(() => store.UserImages.Read(sessionId, imageId), cancellation);

  public async Task<DataContent?> ReadMarkdownImageAsync(MessageRef message, string key,
      CancellationToken cancellation = default) {
    if (message.Role != MessageRole.Assistant || !MarkdownImageTarget.IsKey(key))
      throw new ArgumentException("A managed image requires an assistant message and a valid image key.");
    cancellation.ThrowIfCancellationRequested();
    Task pending = store.MarkdownImageImports.WaitForPendingAsync(sessionId, message.ExecutionId, message.MessageId, cancellation);
    bool alreadyProcessed = pending.IsCompletedSuccessfully;
    DataContent? captured = store.MarkdownImageFiles.Read(sessionId, message, key);
    if (captured is not null || alreadyProcessed)
      return captured;

    await pending;
    return store.MarkdownImageFiles.Read(sessionId, message, key);
  }

  public async Task<ToolCallTranscript?> ReadToolCallTranscriptAsync(
      long expectedHistoryRevision, Guid requestId, string callId, bool returned,
      int? characterLimit = null, CancellationToken cancellation = default) {
    ArgumentOutOfRangeException.ThrowIfNegative(expectedHistoryRevision);
    if (requestId == Guid.Empty)
      throw new ArgumentException("A request identity is required.", nameof(requestId));
    ArgumentException.ThrowIfNullOrWhiteSpace(callId);
    if (characterLimit is < 0)
      throw new ArgumentOutOfRangeException(nameof(characterLimit));

    var read = await ReadUnderLockAsync(() => store.Tools.ReadTranscript(
        sessionId, expectedHistoryRevision, requestId, callId, returned, characterLimit), cancellation);
    if (read is not { } result)
      return null;
    if ((!result.IsAskUser || result.Transcript.InputTruncated) && result.MarkdownOffset is null)
      return result.Transcript;

    // Render captured text after releasing the session guard and database transaction.
    byte[] key = SHA256.HashData(Encoding.UTF8.GetBytes($"{requestId:N}:{returned}:{callId}"));
    var sourceId = new Guid(key.AsSpan(0, 16));
    var transcript = result.Transcript;
    if (result.IsAskUser && !transcript.InputTruncated)
      transcript = transcript with { AskUserMarkdown = AskUserMarkdown.FromInput(transcript.Input, sourceId, cancellation) };
    if (result.MarkdownOffset is { } offset && transcript.Output is { } output)
      transcript = transcript with { OutputMarkdown = TranscriptMarkdownPreview.Format(output, sourceId, offset, cancellation: cancellation) };
    return transcript;
  }

  internal Task<TranscriptHistoryPage> ReadHistoryAsync(
      TranscriptHistoryQuery query, CancellationToken cancellation = default) =>
      ReadUnderLockAsync(() => store.History.Read(sessionId, query), cancellation);

  public Task<CompactionSummary?> ReadCompactionAsync(Guid id, long revision, CancellationToken cancellation = default) =>
      ReadUnderLockAsync(() => store.Compactions.Read(sessionId, revision, id), cancellation);

  public Task<PrepassDetails?> ReadPrepassDetailsAsync(Guid boundaryId, string category,
      long historyRevision, int candidateOffset = 0, int resultOffset = 0, CancellationToken cancellation = default) =>
      ReadUnderLockAsync(() => store.PrepassDetails.Read(sessionId, historyRevision, boundaryId, category,
          candidateOffset, resultOffset), cancellation);

  private async Task<T> ReadUnderLockAsync<T>(Func<T> read, CancellationToken cancellation) {
    using AsyncLock.Lease? held = sessionLock is null ? null : await sessionLock.AcquireAsync(cancellation);
    cancellation.ThrowIfCancellationRequested();
    return read();
  }
}
