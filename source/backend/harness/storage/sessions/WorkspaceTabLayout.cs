namespace Urd.Core.Storage;

// The current host-wide order, with pinned sessions first.
public sealed record WorkspaceTabSnapshot(long Revision, IReadOnlyList<Guid> Tabs, int PinnedCount);

// A conflict returns the current snapshot without changing the saved layout.
public sealed record WorkspaceTabResult(WorkspaceTabSnapshot Snapshot, bool Conflict, bool Changed);
