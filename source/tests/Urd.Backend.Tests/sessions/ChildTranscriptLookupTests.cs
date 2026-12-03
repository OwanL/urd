using Urd.Backend.Tests.Support;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Xunit;

namespace Urd.Backend.Tests.Sessions;

public sealed class ChildTranscriptLookupTests {
  [Fact]
  public async Task FindsLiveAndRetainedDescendantsWithoutOpeningThem() {
    using var database = new TemporaryDatabase();
    using UrdStore store = UrdStore.Open(database.Path);
    Guid root = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    SessionRecord child = store.Sessions.CreateSubagent(Guid.NewGuid(), root, "child");
    SessionRecord nested = store.Sessions.CreateSubagent(Guid.NewGuid(), child.Id, "nested");
    await using var manager = new SessionManager(store, _ => throw new InvalidOperationException("Must not run."));
    var live = new SubagentSession(child, store, _ => throw new InvalidOperationException("Must not run."));
    await manager.Registry.RunOpenAsync(() => {
      manager.Registry.TrackChild(live, Guid.Empty);
      return true;
    });

    var liveResult = await manager.FindChildTranscriptAsync(root, child.Id);
    Assert.Same(live, liveResult!.Value.Live);
    Assert.Null(liveResult.Value.RetainedSnapshot);
    var retained = await manager.FindChildTranscriptAsync(root, nested.Id);
    Assert.NotNull(retained);
    Assert.Null(retained.Value.Live);
    Assert.Equal(nested.Id, retained.Value.RetainedSnapshot!.SessionId);
    Assert.True(retained.Value.RetainedSnapshot.AdmissionFenced);
    Assert.False(retained.Value.RetainedSnapshot.CanContinue);
    Assert.Null(manager.Registry.FindPrimary(root));
    Assert.Null(manager.Registry.FindChild(nested.Id));
  }

  [Fact]
  public async Task RejectsWrongRootsMissingRecordsAndCyclesEvenForLiveHandles() {
    using var database = new TemporaryDatabase();
    using UrdStore store = UrdStore.Open(database.Path);
    Guid root = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    Guid other = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    SessionRecord child = store.Sessions.CreateSubagent(Guid.NewGuid(), other, "child");
    SessionRecord nested = store.Sessions.CreateSubagent(Guid.NewGuid(), child.Id, "nested");
    await using var manager = new SessionManager(store, _ => throw new InvalidOperationException("Must not run."));
    await manager.Registry.RunOpenAsync(() => {
      manager.Registry.TrackChild(new SubagentSession(child with { ParentSessionId = root }, store,
          _ => throw new InvalidOperationException("Must not run.")), Guid.Empty);
      return true;
    });

    Assert.Null(await manager.FindChildTranscriptAsync(root, child.Id));
    Assert.Null(await manager.FindChildTranscriptAsync(root, root));
    Assert.Null(await manager.FindChildTranscriptAsync(child.Id, nested.Id));
    Assert.Null(await manager.FindChildTranscriptAsync(root, Guid.NewGuid()));
    database.Execute($"UPDATE sessions SET parent_session_id = '{nested.Id:D}' WHERE session_id = '{child.Id:D}';"); // raw-sql: simulate corrupt ancestry.
    Assert.Null(await manager.FindChildTranscriptAsync(root, nested.Id));

    using var cancellation = new CancellationTokenSource();
    await cancellation.CancelAsync();
    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => manager.FindChildTranscriptAsync(root, nested.Id, cancellation.Token));
  }
}
