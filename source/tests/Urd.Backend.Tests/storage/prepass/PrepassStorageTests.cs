using System.Text;
using Urd.Backend.Tests.Support;
using Urd.Core.Execution;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Xunit;
using static Urd.Backend.Tests.Support.TestAsync;

namespace Urd.Backend.Tests.Storage;

public sealed class PrepassStorageTests {
  [Fact]
  public void TitleClaimIsOneShotAndPruningStatusRetiresByCategory() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    ExecutionIdentity identity = TranscriptWorkFixture.Begin(store, session);

    Assert.True(store.Prepass.TryClaimTitle(identity));
    Assert.False(store.Prepass.TryClaimTitle(identity));
    Assert.Equal("First request", store.Prepass.PublishTitle(identity, "First request"));
    Assert.Null(store.Prepass.PublishTitle(identity, "Replacement title"));
    Assert.True(store.Prepass.WritePruningProgress(identity, Guid.Empty,
        new StartingResourcePruningStatus("tools", "running", 4, 3), null, null));
    Assert.True(store.Prepass.WritePruningProgress(identity, Guid.Empty,
        new StartingResourcePruningStatus("skills", "running", 2, 1), null, null));

    store.SessionExecutions.RequestStop(session, identity.ExecutionId, ownsExecution: true);
    Assert.False(store.Prepass.WritePruningProgress(identity, Guid.Empty,
        new StartingResourcePruningStatus("tools", "running", 4, 3), null, null));
    Assert.True(store.Prepass.WritePruningProgress(identity, Guid.Empty,
        new StartingResourcePruningStatus("tools", "completed", 4, 3), null, null));
    Assert.Equal(ExecutionOutcome.Cancelled,
        store.SessionExecutions.TryFinish(session, identity.ExecutionId, ExecutionOutcome.Completed)!.Outcome);

    SessionSnapshot snapshot = store.Snapshots.ReadPersisted(session);
    Assert.Equal("First request", snapshot.Title);
    Assert.Equal(new[] { ("tools", "completed"), ("skills", "cancelled") },
        snapshot.Pruning!.Select(status => (status.Category, status.State)));

    // A stopped preparation can retry its still-unactivated boundary in a new run,
    // but neither that run nor retiring the old one may replace/replay its title.
    Guid retry = Guid.NewGuid();
    store.UserMessages.Submit(session, 0, new(Guid.NewGuid(), 0, "retry", TestLlmSelection.Default),
        true, retry, null);
    var retryIdentity = new ExecutionIdentity(session, retry, 0);
    Assert.False(store.Prepass.TryClaimTitle(retryIdentity));
    Assert.Null(store.Prepass.PublishTitle(identity, "Late old title"));
    Assert.True(store.Prepass.WritePruningProgress(retryIdentity, Guid.Empty,
        new StartingResourcePruningStatus("skills", "running", 2, 2), null, null));
    Assert.Equal(ExecutionOutcome.Cancelled,
        store.SessionExecutions.TryFinish(session, identity.ExecutionId, ExecutionOutcome.Completed)!.Outcome);
    Assert.Contains(store.Snapshots.ReadPersisted(session).Pruning!,
        status => status.Category == "skills" && status.State == "running");
  }

  [Fact]
  public void PreviewTailsHandleSplitUnicodeAndTitleFailureSurvivesReopen() {
    using var database = new TemporaryDatabase();
    Guid session;
    string longError = new('x', 1100);
    using (UrdStore store = TestStore.Open(database)) {
      session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
      ExecutionIdentity identity = TranscriptWorkFixture.Begin(store, session);
      Assert.True(store.Prepass.TryClaimTitle(identity));
      Assert.True(store.Prepass.RecordModel(identity, "title", TestLlmSelection.UsedSessionResolution));
      Assert.Equal(1L, database.Scalar("SELECT used_session_model FROM session_prepass_details WHERE category = 'title';")); // raw-sql: the session-model stand-in is recorded with the model

      PrepassPreviewWrite highSurrogate = store.Prepass.RecordPreview(identity, "title", "\ud83d");
      Assert.True(highSurrogate.Accepted);
      PrepassPreviewWrite completedPair = store.Prepass.RecordPreview(identity, "title",
          "\ude80" + new string('a', 8191), pendingOutput: highSurrogate.PendingOutput);
      Assert.True(completedPair.Accepted);
      PrepassPreviewWrite outputTail = store.Prepass.RecordPreview(identity, "title", "b",
          pendingOutput: completedPair.PendingOutput);
      Assert.True(outputTail.Accepted);
      Assert.True(store.Prepass.RecordPreview(identity, "title", reasoning: new string('r', 8193)).Accepted);
      Assert.True(store.Prepass.RecordTitleOutcome(identity, "failed", longError));
      Assert.Null(store.Prepass.PublishTitle(identity, "Late title"));
    }

    using UrdStore reopened = UrdStore.Open(database.Path);
    Assert.Null(reopened.Snapshots.ReadPersisted(session).Title);
    // Check the stored bounds directly, before the detail reader trims its own display page.
    var title = Assert.Single(database.ReadRows("""
        SELECT output_text, reasoning_text, output_truncated, reasoning_truncated, state,
            finished_at IS NOT NULL, length(error), llm_selection_json
        FROM session_prepass_details WHERE category = 'title';
        """, row => (Output: row.GetString(0), Reasoning: row.GetString(1), OutputTruncated: row.GetInt64(2),
            ReasoningTruncated: row.GetInt64(3), State: row.GetString(4), Finished: row.GetBoolean(5),
            ErrorLength: row.GetInt64(6), Selection: row.GetString(7))));
    Assert.Equal(new string('a', 8191) + "b", title.Output);
    Assert.Equal(new string('r', 8192), title.Reasoning);
    Assert.Equal(1L, title.OutputTruncated);
    Assert.Equal(1L, title.ReasoningTruncated);
    Assert.Equal("failed", title.State);
    Assert.True(title.Finished);
    Assert.Equal(1024L, title.ErrorLength);
    Assert.Contains(TestLlmSelection.Default.ModelId, title.Selection, StringComparison.Ordinal);
  }

  [Fact]
  public void UsedSessionModelSurvivesSameRunUpdatesAndResetsPerRun() {
    using var database = new TemporaryDatabase();
    Guid session;
    using (UrdStore store = TestStore.Open(database)) {
      session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
      ExecutionIdentity identity = TranscriptWorkFixture.Begin(store, session);
      Assert.True(store.Prepass.WritePruningProgress(identity, Guid.Empty,
          new StartingResourcePruningStatus("tools", "running", 2, 2), null, null));
      Assert.True(store.Prepass.RecordModel(identity, "pruning.tools", TestLlmSelection.UsedSessionResolution));

      // Same-run updates keep whichever recording happened on the running detail.
      Assert.True(store.Prepass.WritePruningProgress(identity, Guid.Empty,
          new StartingResourcePruningStatus("tools", "completed", 2, 1), null, null));
      Assert.Equal(1L, database.Scalar("SELECT used_session_model FROM session_prepass_details WHERE category = 'tools';")); // raw-sql: the last recorded model fact survives same-run updates

      // A new run's detail starts without the previous run's recorded model fact.
      store.SessionExecutions.RequestStop(session, identity.ExecutionId, ownsExecution: true);
      Assert.Equal(ExecutionOutcome.Cancelled,
          store.SessionExecutions.TryFinish(session, identity.ExecutionId, ExecutionOutcome.Completed)!.Outcome);
      Guid retry = Guid.NewGuid();
      var retryIdentity = new ExecutionIdentity(session, retry, 0);
      store.UserMessages.Submit(session, 0, new(Guid.NewGuid(), 0, "retry", TestLlmSelection.Default), true, retry, null);
      Assert.True(store.Prepass.WritePruningProgress(retryIdentity, Guid.Empty,
          new StartingResourcePruningStatus("tools", "running", 2, 2), null, null));
      Assert.Equal(0L, database.Scalar("SELECT used_session_model FROM session_prepass_details WHERE category = 'tools';")); // raw-sql: the recorded model fact resets for a new run
    }

    using UrdStore reopened = UrdStore.Open(database.Path);
    Assert.Contains(reopened.Snapshots.ReadPersisted(session).Pruning!,
        status => status.Category == "tools" && status.State == "running");
  }

  [Fact]
  public void DuplicateTitlesTakeTheLowestFreeSuffixShortenedWithinTheLimit() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    string longBase = new string('b', 30);

    Assert.Equal("Fix login bug", Published(store, "Fix login bug"));
    Assert.Equal("Fix login bug (2)", Published(store, "Fix login bug"));
    Assert.Equal("Fix login bug (3)", Published(store, "Fix login bug"));
    Assert.Equal(longBase, Published(store, longBase));

    string second = Published(store, longBase);
    Assert.Equal(30, second.EnumerateRunes().Count());
    Assert.EndsWith(" (2)", second, StringComparison.Ordinal);
    string third = Published(store, longBase);
    Assert.Equal(30, third.EnumerateRunes().Count());
    Assert.EndsWith(" (3)", third, StringComparison.Ordinal);
  }

  [Fact]
  public async Task ConcurrentStoresPublishingTheSameTitleDoNotCollide() {
    using var database = new TemporaryDatabase();
    ExecutionIdentity first, second;
    using (UrdStore setup = TestStore.Open(database)) {
      first = ClaimTitle(setup);
      second = ClaimTitle(setup);
    }
    using UrdStore storeA = UrdStore.Open(database.Path);
    using UrdStore storeB = UrdStore.Open(database.Path);

    string?[] published = await Task.WhenAll(
        Task.Run(() => storeA.Prepass.PublishTitle(first, "Shared launch")),
        Task.Run(() => storeB.Prepass.PublishTitle(second, "Shared launch"))).WaitAsync(TestTimeout);
    Assert.Equal(storeA.Snapshots.ReadPersisted(first.SessionId).Title, published[0]);
    Assert.Equal(storeB.Snapshots.ReadPersisted(second.SessionId).Title, published[1]);
    string[] titles = published.Select(title => Assert.IsType<string>(title)).ToArray();
    Assert.Equal(["Shared launch", "Shared launch (2)"], [.. titles.OrderBy(title => title, StringComparer.Ordinal)]);

    string[] renamed = await Task.WhenAll(
        Task.Run(() => storeA.Prepass.RenamePrimary(first.SessionId, "Manual name")),
        Task.Run(() => storeB.Prepass.RenamePrimary(second.SessionId, "Manual name"))).WaitAsync(TestTimeout);
    Assert.Equal(["Manual name", "Manual name (2)"], renamed.Order(StringComparer.Ordinal));
  }

  private static string Published(UrdStore store, string title) {
    ExecutionIdentity execution = ClaimTitle(store);
    string published = Assert.IsType<string>(store.Prepass.PublishTitle(execution, title));
    Assert.Equal(published, store.Snapshots.ReadPersisted(execution.SessionId).Title);
    return published;
  }

  private static ExecutionIdentity ClaimTitle(UrdStore store) {
    ExecutionIdentity identity = TranscriptWorkFixture.Begin(store, store.Sessions.CreatePrimary(Guid.NewGuid()).Id);
    Assert.True(store.Prepass.TryClaimTitle(identity));
    return identity;
  }
}
