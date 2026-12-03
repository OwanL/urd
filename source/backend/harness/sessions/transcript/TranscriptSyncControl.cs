namespace Urd.Core.Sessions;

internal sealed record TranscriptSyncSource(long HistoryRevision, long PositionVersion);

internal sealed record TranscriptSyncControl(SessionSnapshot? Snapshot, long SnapshotVersion,
    long QuestionsVersion, string Status, bool HasPendingUserQuestion, ToolDraftUpdate[] Drafts);

internal sealed record TranscriptSyncNeighbor(long Weight, long NeighborWeight, TranscriptEntryRef? Entry);
