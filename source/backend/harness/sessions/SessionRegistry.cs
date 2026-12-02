using Urd.Core.Concurrency;
using Urd.Core.Execution;

namespace Urd.Core.Sessions;

// Owns live session handles and serializes admission against shutdown.
internal sealed class SessionRegistry {
  private readonly AsyncLock sessionsLock = new();
  private readonly Lock inputAdmission = new();
  private readonly Dictionary<Guid, PrimarySession> sessions = new();
  private readonly Dictionary<Guid, (SubagentSession Session, PrimarySession? Primary)> children = new();
  private readonly Dictionary<Guid, HashSet<Guid>> childrenByParent = new();
  private readonly Dictionary<(Guid Parent, Guid Execution, Guid Request, string Call), SubagentSession> childrenByCall = new();
  private readonly List<SubagentSession> childrenPendingProcessCleanup = [];
  private volatile TaskCompletionSource? shutdown;
  private int childAdmissions;
  private TaskCompletionSource? childAdmissionsDrained;
  private bool shutdownSnapshotTaken;

  internal async Task<T> RunOpenAsync<T>(Func<T> work, CancellationToken cancellation = default) {
    using var held = await sessionsLock.AcquireAsync(cancellation);
    ThrowIfShuttingDown();
    return work();
  }

  // The provider policy check and child creation use this same tree gate. For an unopened
  // primary, keep the membership check and write together so no handle opens between them.
  internal async Task<T> RunOpenForPrimaryTreeAsync<T>(Guid primaryId, Func<T> work, CancellationToken cancellation) {
    PrimarySession primary;
    using (await sessionsLock.AcquireAsync(cancellation)) {
      ThrowIfShuttingDown();
      if (FindPrimary(primaryId) is not { } live)
        return work();
      primary = live;
    }
    using var tree = await primary.TreeLock.AcquireAsync(cancellation);
    return await RunOpenAsync(work, cancellation);
  }

  internal Task WithTreeAsync(SessionBase primary, Action<SessionBase[]> change) => WithTreeAsync(primary, tree => {
    change(tree);
    return true;
  });

  // The tree gate freezes membership, then session guards (root to leaf) freeze execution
  // state. A membership lookup or publication can briefly take sessionsLock; never wait for
  // a tree gate or session guard while holding it. Never join work or callbacks under guards.
  internal async Task<T> WithTreeAsync<T>(SessionBase primary, Func<SessionBase[], T> change) {
    using var treeGate = await ((PrimarySession)primary).TreeLock.AcquireAsync();
    SessionBase[] tree;
    using (await sessionsLock.AcquireAsync())
      tree = [primary, .. LiveDescendantIds(primary.Id).Select(id => children[id].Session)];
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

  internal async Task<T?> WithChildAdmissionAsync<T>(ExecutionIdentity parent,
      Func<Task<T?>> admit, CancellationToken cancellation) {
    var lineage = new List<SessionBase>();
    PrimarySession primary;
    using (await sessionsLock.AcquireAsync(cancellation)) {
      if (shutdown is not null)
        return default;

      Guid id = parent.SessionId;
      while (FindChild(id) is { } child) {
        lineage.Add(child);
        id = child.ParentSessionId;
      }
      primary = FindPrimary(id) ?? throw new InvalidOperationException("The child has no live owner.");
    }

    using var treeGate = await primary.TreeLock.AcquireAsync(cancellation);
    using (await sessionsLock.AcquireAsync(cancellation)) {
      if (shutdown is not null)
        return default;
      // A recovered iteration may reuse the durable ID, but it cannot inherit a queued
      // admission from another live handle.
      if (FindPrimary(primary.Id) != primary || lineage.Any(owner => FindChild(owner.Id) != owner))
        throw new InvalidOperationException("The child no longer has its live owner.");
    }
    lineage.Add(primary);
    return await AdmitUnderAncestorAsync(lineage.Count - 1);

    Task<T?> AdmitUnderAncestorAsync(int index) {
      if (index < 0)
        return AdmitWhileOpenAsync(admit, cancellation);
      return lineage[index].WithChildOwnerAsync(index == 0 ? parent : null,
          () => AdmitUnderAncestorAsync(index - 1), cancellation);
    }
  }

  // Reserve only after the owner guards are acquired. Shutdown declines later admissions;
  // ones already reserved may publish their handles and must be included in its snapshot.
  private async Task<T?> AdmitWhileOpenAsync<T>(Func<Task<T?>> admit, CancellationToken cancellation) {
    using (await sessionsLock.AcquireAsync(cancellation)) {
      if (shutdown is not null)
        return default;
      childAdmissions++;
    }
    try {
      return await admit();
    } finally {
      using var held = await sessionsLock.AcquireAsync(CancellationToken.None);
      if (--childAdmissions == 0)
        childAdmissionsDrained?.TrySetResult();
    }
  }

  internal PrimarySession? FindPrimary(Guid id) => sessions.GetValueOrDefault(id);
  internal PrimarySession TrackPrimary(PrimarySession session) {
    sessions.Add(session.Id, session);
    return session;
  }
  // Caller holds the registry lock.
  internal SubagentSession? FindChild(Guid id) => children.GetValueOrDefault(id).Session;

  // Called under a reserved child admission, with the primary tree gate still held.
  internal async Task RegisterChildAsync(SubagentSession child, Guid parentExecutionId) {
    using var held = await sessionsLock.AcquireAsync();
    TrackChild(child, parentExecutionId);
  }

  // Caller holds sessionsLock. Test fixtures can also inject children of unopened primaries.
  internal void TrackChild(SubagentSession child, Guid parentExecutionId) {
    PrimarySession? primary = FindPrimary(child.ParentSessionId) ?? children.GetValueOrDefault(child.ParentSessionId).Primary;
    child.ParentExecutionId = parentExecutionId;
    children.Add(child.Id, (child, primary));
    if (!childrenByParent.TryGetValue(child.ParentSessionId, out HashSet<Guid>? siblings)) {
      siblings = [];
      childrenByParent.Add(child.ParentSessionId, siblings);
    }
    siblings.Add(child.Id);
    if (child.OwningRequestId is { } requestId)
      childrenByCall.Add((child.ParentSessionId, parentExecutionId, requestId, child.OwningCallId), child);
  }

  // Activity never opens a saved handle. The tree gate keeps live edges stable while
  // the caller takes only the needed session guards in root-to-leaf order.
  internal async Task<T?> WithActivityRootAsync<T>(Guid rootId, bool readOnly,
      Func<PrimarySession, Task<T?>> work, CancellationToken cancellation) {
    PrimarySession root;
    using (await sessionsLock.AcquireAsync(cancellation)) {
      if ((!readOnly && shutdown is not null) || FindPrimary(rootId) is not { IsClosed: false } live)
        return default;
      root = live;
    }
    using var treeGate = await root.TreeLock.AcquireAsync(cancellation);
    using var rootLease = await root.LockAsync(cancellation);
    return root.IsClosed || (!readOnly && shutdown is not null) ? default : await work(root);
  }

  // Exact request and execution are part of the live edge. Caller holds the tree gate.
  internal async Task<SubagentSession?> FindActivityChildAsync(Guid parentId, Guid executionId, Guid requestId,
      string callId, CancellationToken cancellation) {
    using var held = await sessionsLock.AcquireAsync(cancellation);
    return childrenByCall.GetValueOrDefault((parentId, executionId, requestId, callId));
  }

  internal async Task<List<SubagentSession>?> FindActivityPathAsync(Guid rootId, Guid sessionId, int maxDepth,
      CancellationToken cancellation) {
    using var held = await sessionsLock.AcquireAsync(cancellation);
    var path = new List<SubagentSession>();
    for (Guid id = sessionId; id != rootId;) {
      if (path.Count == maxDepth || FindChild(id) is not { } child)
        return null;
      path.Add(child);
      id = child.ParentSessionId;
    }
    return path;
  }

  // Recheck shutdown at the signal, not just before waiting for the ownership path. This
  // call only signals cancellation; it does not wait for the tool or its callbacks.
  internal async Task<bool> SignalActivityStopAsync(Func<bool> signal, CancellationToken cancellation) {
    using var held = await sessionsLock.AcquireAsync(cancellation);
    cancellation.ThrowIfCancellationRequested();
    return shutdown is null && signal();
  }

  // Caller holds the registry lock. Do not follow branches through an unregistered parent.
  internal IReadOnlyList<Guid> LiveDescendantIds(Guid primaryId) {
    if (!childrenByParent.TryGetValue(primaryId, out HashSet<Guid>? direct))
      return [];

    List<Guid> descendants = [.. direct];
    for (int i = 0; i < descendants.Count; i++) {
      if (childrenByParent.TryGetValue(descendants[i], out HashSet<Guid>? nested))
        descendants.AddRange(nested);
    }
    return descendants;
  }

  internal async Task UntrackPrimaryAsync(Guid id) {
    using var held = await sessionsLock.AcquireAsync();
    sessions.Remove(id);
  }

  internal async Task UntrackChildAsync(Guid id) {
    SubagentSession? child;
    using (await sessionsLock.AcquireAsync())
      child = FindChild(id);
    if (child is not null)
      await UntrackChildAsync(child);
  }

  internal async Task UntrackChildAsync(SubagentSession child, bool retainForShutdown = false) {
    PrimarySession? primary;
    using (await sessionsLock.AcquireAsync()) {
      var member = children.GetValueOrDefault(child.Id);
      if (member.Session != child)
        return;
      primary = member.Primary;
    }
    // Cleanup has released the child's guard. Take the tree gate before changing membership.
    using var treeGate = primary is null ? default(AsyncLock.Lease?) : await primary.TreeLock.AcquireAsync();
    using var held = await sessionsLock.AcquireAsync();
    if (FindChild(child.Id) != child)
      return;
    children.Remove(child.Id);
    HashSet<Guid> siblings = childrenByParent[child.ParentSessionId];
    siblings.Remove(child.Id);
    if (siblings.Count == 0)
      childrenByParent.Remove(child.ParentSessionId);
    if (child.OwningRequestId is { } requestId)
      childrenByCall.Remove((child.ParentSessionId, child.ParentExecutionId, requestId, child.OwningCallId));
    // A fence can precede the snapshot while reserved admissions finish. Keep failed
    // process owners until the snapshot has actually taken responsibility for them.
    if (retainForShutdown && !shutdownSnapshotTaken)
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
    return [.. sessions.Values.Where(session => !session.IsClosed), .. children.Values.Select(member => member.Session)];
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
          ? primary : FindChild(id), cancellation);

  // Callers hold their session guard for the durable admission decision. Shutdown never
  // takes a session guard while holding this gate.
  internal T DecideInputAdmission<T>(Func<bool, T> decide) {
    lock (inputAdmission)
      return decide(shutdown is null);
  }

  internal async Task<(TaskCompletionSource Shutdown, Task<SessionBase[]>? Handles)> BeginShutdownAsync() {
    using var held = await sessionsLock.AcquireAsync();
    if (shutdown is { } running)
      return (running, null);

    lock (inputAdmission)
      shutdown = new(TaskCreationOptions.RunContinuationsAsynchronously);
    if (childAdmissions == 0)
      return (shutdown, Task.FromResult(SnapshotForShutdown()));

    childAdmissionsDrained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    return (shutdown, SnapshotAfterChildAdmissionsAsync(childAdmissionsDrained.Task));
  }

  private async Task<SessionBase[]> SnapshotAfterChildAdmissionsAsync(Task admissionsDrained) {
    await admissionsDrained;
    using var held = await sessionsLock.AcquireAsync();
    return SnapshotForShutdown();
  }

  private SessionBase[] SnapshotForShutdown() {
    SessionBase[] handles = [.. sessions.Values, .. children.Values.Select(member => member.Session),
        .. childrenPendingProcessCleanup];
    childrenPendingProcessCleanup.Clear();
    shutdownSnapshotTaken = true;
    return handles;
  }

  internal void ThrowIfShuttingDown() {
    if (shutdown is not null)
      throw new InvalidOperationException("Session shutdown has started for this manager.");
  }
}
