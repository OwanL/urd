using Urd.Core.Context;

namespace Urd.Core.Sessions;

public sealed partial class SessionManager {
  // Unlike GetPrimaryAsync, this can read a retained child and never opens a child for execution.
  public Task<(SessionTranscript Transcript, string? WorkingDirectory)> GetTranscriptAsync(
      Guid sessionId, CancellationToken cancellation = default) => registry.RunOpenAsync(() => {
        SessionBase? open = (SessionBase?)registry.FindPrimary(sessionId) ?? registry.FindChild(sessionId);
        if (open is not null) {
          open.ThrowIfClosed();
          return (open.Transcript, open.WorkingDirectory);
        }
        SessionRecord? record = store.Sessions.Read(sessionId);
        if (record is { Kind: SessionKind.Subagent })
          return (new SessionTranscript(record.Id, store), record.WorkingDirectory);
        if (record is not { Kind: SessionKind.Primary })
          throw new KeyNotFoundException($"Session '{sessionId}' does not exist.");

        PrimarySession primary = registry.TrackPrimary(CreateSession(record));
        return (primary.Transcript, primary.WorkingDirectory);
      }, cancellation);

  internal Task<bool> IsChildTranscriptAsync(Guid primaryId, Guid childId, CancellationToken cancellation) =>
      registry.RunOpenAsync(() => FindChildRecord(primaryId, childId, cancellation) is not null, cancellation);

  // A retained child is read directly from storage and is never opened for execution.
  internal async Task<(SubagentSession? Live, SessionSnapshot? RetainedSnapshot)?> FindChildTranscriptAsync(
      Guid primaryId, Guid childId, CancellationToken cancellation = default) {
    var (record, live) = await registry.RunOpenAsync(() =>
        (FindChildRecord(primaryId, childId, cancellation), registry.FindChild(childId)), cancellation);
    if (record is null)
      return null;
    if (live is { IsClosed: false })
      return (live, null);

    SessionSnapshot stored = store.Snapshots.ReadPersisted(childId);
    SessionWorkingTime? workingTime = stored.WorkingTime;
    if (workingTime is { StartedAt: not null }) {
      SessionWorkingTimeBreakdown? breakdown = workingTime.Breakdown;
      workingTime = workingTime with { StartedAt = null, Breakdown = breakdown is null ? null : breakdown with { Active = null } };
    }
    return (null, stored with {
      WorkingDirectory = record.WorkingDirectory,
      CanContinue = false,
      WorkingTime = workingTime,
      PendingInputs = stored.PendingInputs.Select(input => input with { CanRemove = false }).ToArray()
    });
  }

  // Authorization follows durable parent links, not the potentially stale live registry tree.
  private SessionRecord? FindChildRecord(Guid primaryId, Guid childId, CancellationToken cancellation) {
    if (primaryId == childId || store.Sessions.Read(primaryId) is not { Kind: SessionKind.Primary })
      return null;

    var seen = new HashSet<Guid>();
    Guid current = childId;
    SessionRecord? child = null;
    while (current != primaryId) {
      cancellation.ThrowIfCancellationRequested();
      if (!seen.Add(current) || store.Sessions.Read(current) is not {
          Kind: SessionKind.Subagent, ParentSessionId: Guid parent } record)
        return null;
      child ??= record;
      current = parent;
    }
    return child;
  }

  // HTTP operations that require a primary treat child IDs as absent.
  public Task<PrimarySession?> FindPrimaryAsync(Guid sessionId, CancellationToken cancellation = default) =>
      registry.RunOpenAsync(() => FindPrimary(sessionId, rejectChild: false), cancellation);

  public async Task<SubagentView?> ReadSubagentViewAsync(Guid sessionId, CancellationToken cancellation = default) {
    SubagentSession? child = await registry.RunOpenAsync(() => registry.FindChild(sessionId), cancellation);
    if (child is null)
      return store.Snapshots.ReadSubagentView(sessionId, live: false).View;
    SubagentView? view = await child.ReadUnderLockAsync(() => child.ReadSubagentView(), cancellation);
    bool stillLive = await registry.RunOpenAsync(() => registry.FindChild(sessionId) == child, cancellation);
    return stillLive ? view : store.Snapshots.ReadSubagentView(sessionId, live: false).View;
  }
}
