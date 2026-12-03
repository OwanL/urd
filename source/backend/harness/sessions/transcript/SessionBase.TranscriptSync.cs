namespace Urd.Core.Sessions;

public abstract partial class SessionBase {
  internal async Task<TranscriptSyncControl> ReadTranscriptSyncAsync(long? knownSnapshotVersion,
      CancellationToken cancellation) {
    using var _ = await sessionLock.AcquireAsync(cancellation);
    ThrowIfClosed();
    var (snapshotVersion, questionsVersion, drafts) = notifications.ReadTranscriptSync();
    string currentStatus = status.ReadCurrent(IsAcceptingWork, needsAttention, CurrentExecution, pauses);
    SessionSnapshot? snapshot = snapshotVersion == knownSnapshotVersion ? null : ReadSnapshotLocked();
    return new(snapshot, snapshotVersion, questionsVersion, currentStatus, HasPendingUserQuestion, drafts);
  }
}
