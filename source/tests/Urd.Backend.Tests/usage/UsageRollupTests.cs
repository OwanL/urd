using Microsoft.Data.Sqlite;
using Urd.Backend.Tests.Support;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Urd.Core.Usage;
using Xunit;

namespace Urd.Backend.Tests.Usage;

public sealed class UsageRollupTests {
  private static readonly DateTimeOffset Started = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);

  [Fact]
  public void LifetimeTotalsMatchLedgerThroughReducedCheckpointsRetryRecoveryAndHistoryEdit() {
    using var database = new TemporaryDatabase();
    using UrdStore store = UrdStore.Open(database.Path);
    Guid primary = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    Guid helper = store.Sessions.CreateSubagent(Guid.NewGuid(), primary, "helper").Id;
    Guid nested = store.Sessions.CreateSubagent(Guid.NewGuid(), helper, "nested").Id;
    Guid unrelated = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    TranscriptWorkFixture history = TranscriptWorkFixture.Append(store, primary, 1);
    history.Settle(store);
    TranscriptEntryRef user = Assert.Single(store.History.Read(primary, new(TranscriptHistoryMode.Latest, 0)).Entries,
        entry => entry.Entry.Kind == TranscriptEntryKind.User).Entry;
    UsageRequest own = NewRequest(primary, 0.000000001m) with { ExecutionId = history.Run.ExecutionId };
    store.Usage.Begin(Settle(own));
    store.Usage.Begin(Settle(NewRequest(unrelated, 20m)));
    store.Usage.Begin(Settle(NewRequest(null, 30m)));
    AssertLifetime(store, primary, new(0.000000001m, 1, 0, 0, 0));
    AssertLifetime(store, helper, new(0m, 0, 0, 0, 0));

    UsageRequest attempt = NewRequest(nested) with { IsEstimate = true };
    store.Usage.Begin(attempt);
    store.Usage.Begin(attempt);
    AssertLifetime(store, primary, new(0.000000001m, 2, 1, 1, 1));
    store.Usage.Update(attempt with { CostUsd = 0.000000030m });
    AssertLifetime(store, primary, new(0.000000031m, 2, 1, 0, 1));
    store.Usage.Update(attempt with { CostUsd = 0.000000010m });
    AssertLifetime(store, primary, new(0.000000011m, 2, 1, 0, 1));
    UsageRequest failed = Settle(attempt with { CostUsd = 0.000000005m, Problem = "retry" });
    store.Usage.Update(failed);
    store.Usage.Update(failed);
    AssertLifetime(store, nested, new(0.000000005m, 1, 1, 1, 0));
    AssertLifetime(store, helper, new(0m, 0, 0, 0, 0));

    UsageRequest retry = NewRequest(nested, 0.000000002m) with { ExecutionId = attempt.ExecutionId };
    store.Usage.Begin(retry);
    AssertLifetime(store, primary, new(0.000000008m, 3, 1, 1, 1));
    store.Usage.RecoverInterrupted();
    store.Usage.RecoverInterrupted();
    var expected = new UsageTotals(0.000000008m, 3, 2, 2, 0);
    AssertLifetime(store, primary, expected);

    store.MessageEdits.Replace(primary, new(Guid.NewGuid(), new(user.ExecutionId, user.EntryId, MessageRole.User, 0),
        "replacement", TestLlmSelection.Default));
    AssertLifetime(store, primary, expected);
    AssertLifetime(store, unrelated, new(20m, 1, 0, 0, 0));
  }

  [Fact]
  public void BatchLifetimeTotalsMatchIndividualReadsForOpenClosedMissingAndOrphanSessions() {
    using var database = new TemporaryDatabase();
    using UrdStore store = UrdStore.Open(database.Path);
    Guid primary = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    Guid helper = store.Sessions.CreateSubagent(Guid.NewGuid(), primary, "helper").Id;
    Guid nested = store.Sessions.CreateSubagent(Guid.NewGuid(), helper, "nested").Id;
    Guid closed = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    Guid orphan = Guid.NewGuid();
    Guid missing = Guid.NewGuid();
    store.Usage.Begin(Settle(NewRequest(primary, 0.000000003m)));
    store.Usage.Begin(NewRequest(helper, 0.000000005m));
    store.Usage.Begin(Settle(NewRequest(nested, 0.000000007m)));
    store.Usage.Begin(NewRequest(closed, 0.000000011m));
    store.Usage.Begin(NewRequest(orphan, 0.000000013m));
    Assert.True(store.DeletePrimarySession(closed));

    Guid[] ids = [primary, helper, nested, closed, orphan, missing, primary];
    IReadOnlyDictionary<Guid, UsageTotals> totals = store.Usage.ReadLifetimeTotals(ids);
    Assert.Equal(6, totals.Count);
    Assert.Equal(new(0.000000015m, 3, 0, 0, 1), totals[primary]);
    Assert.Equal(new(0.000000005m, 1, 0, 0, 1), totals[helper]);
    Assert.Equal(new(0.000000007m, 1, 0, 0, 0), totals[nested]);
    Assert.Equal(new(0.000000011m, 1, 1, 1, 0), totals[closed]);
    Assert.Equal(new(0.000000013m, 1, 0, 0, 1), totals[orphan]);
    Assert.Equal(new(0m, 0, 0, 0, 0), totals[missing]);

    foreach (Guid id in ids.Distinct())
      Assert.Equal(store.ReadUsage(id).Totals, totals[id]);
  }

  [Fact]
  public void BatchLifetimeTotalsEnforcesMaximumInputSizeAndSupportsEmptyInput() {
    using var database = new TemporaryDatabase();
    using UrdStore store = UrdStore.Open(database.Path);
    Assert.Empty(store.Usage.ReadLifetimeTotals(Array.Empty<Guid>()));
    Assert.Throws<ArgumentOutOfRangeException>(() => store.Usage.ReadLifetimeTotals(
        Enumerable.Range(0, 129).Select(_ => Guid.NewGuid()).ToArray()));
    Assert.Equal(128, store.Usage.ReadLifetimeTotals(Enumerable.Range(0, 128)
        .Select(_ => Guid.NewGuid()).ToArray()).Count);
  }

  [Fact]
  public void ChangesNotifyOnlyCommittedAffectedSummaries() {
    using var database = new TemporaryDatabase();
    using UrdStore store = UrdStore.Open(database.Path);
    Guid primary = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    Guid helper = Guid.NewGuid();
    UsageRequest request = NewRequest(helper);
    // An independently attributed ID may exist before its helper is created.
    store.Usage.Begin(request);
    AssertLifetime(store, primary, new(0m, 0, 0, 0, 0));
    store.Sessions.CreateSubagent(helper, primary, "late");
    AssertLifetime(store, primary, new(0m, 1, 0, 1, 1));
    var observed = new List<(Guid Id, UsageTotals Totals)>();
    store.Usage.Changed += id => observed.Add((id, store.ReadUsage(id, detail: false).Totals));

    store.Usage.Begin(request);
    store.Usage.Update(request with { Model = "same-totals" });
    Assert.Throws<InvalidOperationException>(() => store.Usage.Update(request with { SessionId = primary }));
    store.Usage.Begin(NewRequest(null));
    Assert.Empty(observed);

    store.Usage.Update(Settle(request with { CostUsd = 0m }));
    var expected = new UsageTotals(0m, 1, 0, 0, 0);
    Assert.Equal(new[] { (helper, expected), (primary, expected) }, observed);
  }

  [Fact]
  public void Schema63BackfillRollsBackThenRetriesWithoutChangingOpenOrClosedUsage() {
    using var database = new TemporaryDatabase();
    Guid primary, helper, nested, closed;
    UsageSummary openReport, globalReport;
    using (UrdStore store = UrdStore.Open(database.Path)) {
      primary = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
      helper = store.Sessions.CreateSubagent(Guid.NewGuid(), primary, "helper").Id;
      nested = store.Sessions.CreateSubagent(Guid.NewGuid(), helper, "nested").Id;
      closed = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
      store.Usage.Begin(Settle(NewRequest(helper)));
      store.Usage.Begin(NewRequest(nested, 0.000000002m));
      store.Usage.Begin(Settle(NewRequest(closed, 0.000000003m)));
      store.Usage.Begin(Settle(NewRequest(null, 0.000000004m)));
      Assert.True(store.DeletePrimarySession(closed));
      openReport = store.ReadUsage(primary);
      globalReport = store.ReadUsage(null, Started, Started);
    }

    database.RemoveMarkdownImageDimensions();
    database.RemovePromptQueueSchema();

    database.RemoveUsageRollupSchema();
    Guid blocker = Guid.NewGuid();
    // This local row fits in Int64, but the ancestor total must fail after the local backfill.
    database.Execute($"""
      PRAGMA user_version = 63;
      INSERT INTO usage_requests (id, session_id, started_at, provider, model, purpose, cost_nano_usd,
          is_estimate, record_json)
      VALUES ('{blocker:D}', '{helper:D}', '2026-11-28T12:00:00.0000000+00:00', 'p', 'm', 'test',
          9223372036854775807, 0, 'null');
      """);
    SqliteException failure = Assert.Throws<SqliteException>(() => UrdStore.Open(database.Path));
    Assert.Contains("integer overflow", failure.Message, StringComparison.Ordinal);
    Assert.Equal(63L, database.Scalar("PRAGMA user_version;")); // raw-sql: failure retains source version
    Assert.Equal(0L, database.Scalar("SELECT COUNT(*) FROM sqlite_schema WHERE name = 'session_usage_rollups' OR name GLOB 'usage_rollup_*';")); // raw-sql: no table or triggers survive failed backfill
    Assert.Equal(4L, database.Scalar("SELECT COUNT(*) FROM usage_requests;")); // raw-sql: the historical ledger and blocking input survive rollback
    Assert.Equal(1L, database.Scalar("SELECT COUNT(*) FROM closed_session_usage;")); // raw-sql: retained closure data survives rollback
    database.Execute($"DELETE FROM usage_requests WHERE id = '{blocker:D}';");

    using (UrdStore upgraded = UrdStore.Open(database.Path)) {
      Assert.Equal(TemporaryDatabase.CurrentSchemaVersion, database.Scalar("PRAGMA user_version;")); // raw-sql: retry upgrades the original profile
      AssertLifetime(upgraded, primary, openReport.Totals);
      AssertLifetime(upgraded, helper, new(0m, 1, 0, 1, 0));
      AssertLifetime(upgraded, nested, new(0.000000002m, 1, 0, 0, 1));
      AssertLifetime(upgraded, closed, new(0.000000003m, 1, 0, 0, 0));
      Assert.Equal(openReport.Recent, upgraded.ReadUsage(primary).Recent);
      Assert.Equal(globalReport.Totals, upgraded.ReadUsage(null, Started, Started, detail: false).Totals);
      Assert.Equal(globalReport.Recent, upgraded.ReadUsage(null, Started, Started).Recent);
    }

    using UrdStore reopened = UrdStore.Open(database.Path);
    AssertLifetime(reopened, primary, openReport.Totals);
    AssertLifetime(reopened, closed, new(0.000000003m, 1, 0, 0, 0));
  }

  private static void AssertLifetime(UrdStore store, Guid session, UsageTotals expected) {
    Assert.Equal(expected, store.ReadUsage(session).Totals);
    UsageSummary compact = store.ReadUsage(session, detail: false);
    Assert.Equal(expected, compact.Totals);
    Assert.True(compact.TotalsComplete);
    Assert.Empty(compact.Breakdown);
    Assert.Empty(compact.History);
    Assert.Empty(compact.Recent);
  }

  private static UsageRequest NewRequest(Guid? session, decimal? cost = null) => new(Guid.NewGuid(), session,
      "provider", "model", "conversation", Started, null, cost, false, null, null, null, Guid.NewGuid(), Guid.NewGuid());

  private static UsageRequest Settle(UsageRequest request) => request with { FinishedAt = request.StartedAt };
}
