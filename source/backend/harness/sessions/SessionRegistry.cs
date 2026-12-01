using Urd.Core.Concurrency;
using Urd.Core.Execution;

namespace Urd.Core.Sessions;

// Owns live session handles and serializes admission against shutdown.
internal sealed class SessionRegistry {
  private readonly AsyncLock sessionsLock = new();
  private readonly Lock inputAdmission = new();
  private readonly Dictionary<Guid, PrimarySession> sessions = new();
  private readonly Dictionary<Guid, SubagentSession> children = new();
  private readonly List<SubagentSession> childrenPendingProcessCleanup = [];
  private volatile TaskCompletionSource? shutdown;

  internal async Task<T> RunOpenAsync<T>(Func<T> work, CancellationToken cancellation = default) {
    using var held = await sessionsLock.AcquireAsync(cancellation);
    ThrowIfShuttingDown();
    return work();
  }

  internal Task WithTreeAsync(SessionBase primary, Action<SessionBase[]> change) => WithTreeAsync(primary, tree => {
    change(tree);
    return true;
  });

  // Hold all live guards while deciding interruption, so provider pauses, child starts and
  // settlement cannot cross the checkpoint. Never join cancellation or work under these guards.
  internal async Task<T> WithTreeAsync<T>(SessionBase primary, Func<SessionBase[], T> change) {
    using var held = await sessionsLock.AcquireAsync();
    SessionBase[] tree = [primary, .. LiveDescendantIds(primary.Id).Select(id => children[id])];
    var leases = new AsyncLock.Lease[tree.Length];
    int acquired = 0;
    try {
      for (; acquired < tree.Length; acquired++)
        leases[acquired] = await tree[acquired].LockAsync();
      return change(tree);
    } finally {
      while (acquired > 0)
        leases[--acquired].Dispose();
    }
  }

  // Lock order is registry, then owning sessions from the primary down. Shutdown snapshots
  // the registry under this gate; Stop changes each owner's state under its session lock.
  internal async Task<T?> WithChildAdmissionAsync<T>(ExecutionIdentity parent,
      Func<Task<T?>> admit, CancellationToken cancellation) {
    using var held = await sessionsLock.AcquireAsync(cancellation);
    if (shutdown is not null)
      return default;

    var lineage = new List<SessionBase>();
    Guid id = parent.SessionId;
    while (FindChild(id) is { } child) {
      lineage.Add(child);
      id = child.ParentSessionId;
    }
    lineage.Add(FindPrimary(id) ?? throw new InvalidOperationException("The child has no live owner."));
    return await AdmitUnderAncestorAsync(lineage.Count - 1);

    Task<T?> AdmitUnderAncestorAsync(int index) {
      if (index < 0)
        return admit();
      return lineage[index].WithChildOwnerAsync(index == 0 ? parent : null,
          () => AdmitUnderAncestorAsync(index - 1), cancellation);
    }
  }

  internal PrimarySession? FindPrimary(Guid id) => sessions.GetValueOrDefault(id);
  internal PrimarySession TrackPrimary(PrimarySession session) {
    sessions.Add(session.Id, session);
    return session;
  }
  // Caller holds the registry lock.
  internal SubagentSession? FindChild(Guid id) => children.GetValueOrDefault(id);
  internal void TrackChild(SubagentSession child) => children.Add(child.Id, child);

  // Caller holds the registry lock. Do not follow branches through an unregistered parent.
  internal IReadOnlyList<Guid> LiveDescendantIds(Guid primaryId) {
    if (children.Count == 0)
      return [];

    var byParent = children.Values.ToLookup(child => child.ParentSessionId, child => child.Id);
    List<Guid> descendants = [.. byParent[primaryId]];
    for (int i = 0; i < descendants.Count; i++)
      descendants.AddRange(byParent[descendants[i]]);
    return descendants;
  }

  internal async Task UntrackPrimaryAsync(Guid id) {
    using var held = await sessionsLock.AcquireAsync();
    sessions.Remove(id);
  }

  internal async Task UntrackChildAsync(Guid id, bool retainForShutdown = false) {
    using var held = await sessionsLock.AcquireAsync();
    // A finished child is no longer addressable. Keep failed process owners for shutdown
    // unless its snapshot already took ownership of this child.
    if (children.Remove(id, out SubagentSession? child) && retainForShutdown && shutdown is null)
      childrenPendingProcessCleanup.Add(child);
  }

  internal async Task<PrimarySession?> FindLivePrimaryAsync(Guid id) {
    using var held = await sessionsLock.AcquireAsync();
    return FindPrimary(id);
  }

  internal async Task<bool> IsChildAsync(Guid id) {
    using var held = await sessionsLock.AcquireAsync();
    return children.ContainsKey(id);
  }

  internal async Task<SessionBase[]> SnapshotAsync(CancellationToken cancellation = default) {
    using var held = await sessionsLock.AcquireAsync(cancellation);
    return [.. sessions.Values.Where(session => !session.IsClosed), .. children.Values];
  }

  internal async Task<HashSet<Guid>> LiveIdsAsync(CancellationToken cancellation = default) {
    using var held = await sessionsLock.AcquireAsync(cancellation);
    return [.. sessions.Values.Where(session => !session.IsClosed).Select(session => session.Id), .. children.Keys];
  }

  internal async Task<bool> IsLiveAsync(Guid id, CancellationToken cancellation = default) {
    using var held = await sessionsLock.AcquireAsync(cancellation);
    return sessions.GetValueOrDefault(id) is { IsClosed: false } || children.ContainsKey(id);
  }

  internal Task<SessionBase?> FindOpenAsync(Guid id, CancellationToken cancellation = default) =>
      RunOpenAsync<SessionBase?>(() => sessions.GetValueOrDefault(id) is { IsClosed: false } primary
          ? primary : children.GetValueOrDefault(id), cancellation);

  // Callers hold their session guard for the durable admission decision. Shutdown never
  // takes a session guard while holding this gate.
  internal T DecideInputAdmission<T>(Func<bool, T> decide) {
    lock (inputAdmission)
      return decide(shutdown is null);
  }

  internal async Task<(TaskCompletionSource Shutdown, SessionBase[]? Handles)> BeginShutdownAsync() {
    using var held = await sessionsLock.AcquireAsync(CancellationToken.None);
    SessionBase[]? handles = null;
    if (shutdown is null) {
      lock (inputAdmission)
        shutdown = new(TaskCreationOptions.RunContinuationsAsynchronously);
      handles = [.. sessions.Values, .. children.Values, .. childrenPendingProcessCleanup];
      childrenPendingProcessCleanup.Clear();
    }
    return (shutdown, handles);
  }

  internal void ThrowIfShuttingDown() {
    if (shutdown is not null)
      throw new InvalidOperationException("Session shutdown has started for this manager.");
  }
}
