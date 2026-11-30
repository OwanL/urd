using Urd.Backend.Tests.Support;
using Urd.Core.Preferences;
using Urd.Core.Storage;
using Xunit;

namespace Urd.Backend.Tests.Storage;

public sealed class SubagentDiscoveryStorageTests {
  [Fact]
  public void LegacyCallFindsOnlyItsUniqueStartedChildAndStopsAfterParentEdit() {
    using var database = new TemporaryDatabase();
    using UrdStore store = UrdStore.Open(database.Path);
    Guid parent = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    const string callId = "legacy-call";
    Guid request = SeedStartedSubagentCall(database, parent, callId);
    Guid child = store.Sessions.CreateSubagent(Guid.NewGuid(), parent, callId).Id;

    Assert.Equal(child, store.Sessions.FindSubagentByCall(parent, request, callId)!.Id);
    Assert.Null(store.Sessions.FindSubagentByCall(parent, Guid.NewGuid(), callId));

    database.Execute($"UPDATE sessions SET history_revision = 1 WHERE session_id = '{parent:D}';"); // raw-sql: simulate an edit that invalidates legacy history evidence.
    Assert.Null(store.Sessions.FindSubagentByCall(parent, request, callId));
  }

  [Fact]
  public void LegacyDiscoveryRejectsRepeatedStartedCallsAndAmbiguousChildren() {
    using var database = new TemporaryDatabase();
    using UrdStore store = UrdStore.Open(database.Path);

    Guid repeatedCallParent = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    const string repeatedCallId = "repeated-call";
    Guid firstRequest = SeedStartedSubagentCall(database, repeatedCallParent, repeatedCallId);
    SeedStartedSubagentCall(database, repeatedCallParent, repeatedCallId);
    store.Sessions.CreateSubagent(Guid.NewGuid(), repeatedCallParent, repeatedCallId);
    Assert.Null(store.Sessions.FindSubagentByCall(repeatedCallParent, firstRequest, repeatedCallId));

    Guid ambiguousChildParent = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    const string ambiguousCallId = "ambiguous-child";
    Guid request = SeedStartedSubagentCall(database, ambiguousChildParent, ambiguousCallId);
    store.Sessions.CreateSubagent(Guid.NewGuid(), ambiguousChildParent, ambiguousCallId);
    store.Sessions.CreateSubagent(Guid.NewGuid(), ambiguousChildParent, ambiguousCallId);
    Assert.Null(store.Sessions.FindSubagentByCall(ambiguousChildParent, request, ambiguousCallId));
  }

  [Fact]
  public void ExactRequestLinksWinForDuplicateCallIdsAndSurviveParentEdits() {
    using var database = new TemporaryDatabase();
    using UrdStore store = UrdStore.Open(database.Path);
    Guid parent = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    const string callId = "shared-call";
    Guid firstRequest = SeedStartedSubagentCall(database, parent, callId);
    Guid firstChild = store.Sessions.CreateSubagent(Guid.NewGuid(), parent, callId,
        owningRequestId: firstRequest).Id;
    Guid secondRequest = SeedStartedSubagentCall(database, parent, callId);
    Guid secondChild = store.Sessions.CreateSubagent(Guid.NewGuid(), parent, callId,
        owningRequestId: secondRequest).Id;

    Assert.Equal(firstChild, store.Sessions.FindSubagentByCall(parent, firstRequest, callId)!.Id);
    Assert.Equal(secondChild, store.Sessions.FindSubagentByCall(parent, secondRequest, callId)!.Id);

    database.Execute($"UPDATE sessions SET history_revision = 1 WHERE session_id = '{parent:D}';"); // raw-sql: exact request links remain durable across parent history edits.
    Assert.Equal(firstChild, store.Sessions.FindSubagentByCall(parent, firstRequest, callId)!.Id);
    Assert.Equal(secondChild, store.Sessions.FindSubagentByCall(parent, secondRequest, callId)!.Id);
  }

  [Fact]
  public void LiveDiscoverySamplesOwnDurationAndCostWithoutIncludingDescendants() {
    using var database = new TemporaryDatabase();
    using UrdStore store = UrdStore.Open(database.Path);
    Guid parent = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    Guid child = store.Sessions.CreateSubagent(Guid.NewGuid(), parent, "child").Id;
    Guid nested = store.Sessions.CreateSubagent(Guid.NewGuid(), child, "nested").Id;
    Guid waiting = store.Sessions.CreateSubagent(Guid.NewGuid(), parent, "waiting").Id;
    Guid run = Guid.NewGuid();
    string started = DateTimeOffset.UtcNow.AddSeconds(-5).ToString("O");
    database.Execute($"""
      INSERT INTO execution_runs (session_id, run_id, history_revision, kind, llm_selection_json, working_started_at)
      VALUES ('{child:D}', '{run:D}', 0, 1, 'null', '{started}');
      INSERT INTO usage_requests (id, session_id, started_at, provider, model, purpose, cost_nano_usd, is_estimate, problem, record_json)
      VALUES ('{Guid.NewGuid():D}', '{child:D}', '{started}', 'p', 'm', 'chat', 250000000, 0, NULL, 'null'),
          ('{Guid.NewGuid():D}', '{child:D}', '{started}', 'p', 'm', 'chat', NULL, 0, 'missing', 'null'),
          ('{Guid.NewGuid():D}', '{nested:D}', '{started}', 'p', 'm', 'chat', 900000000, 0, NULL, 'null');
      """); // raw-sql: seed independent accounting and an active working interval.

    var discoveries = store.Sessions.ReadSubagentDiscoveries([waiting, child, nested], _ => ModelBucket.Small);
    Assert.Equal(new[] { waiting, child, nested }, discoveries.Select(item => item.Id));
    Assert.Null(discoveries[0].ElapsedMilliseconds);
    Assert.Null(discoveries[0].OwnCost.Usd);
    Assert.False(discoveries[0].OwnCost.Partial);
    Assert.True(discoveries[1].ElapsedMilliseconds >= 5000);
    Assert.False(discoveries[1].DurationIncomplete);
    Assert.Equal(0.25m, discoveries[1].OwnCost.Usd);
    Assert.True(discoveries[1].OwnCost.Partial);
    Assert.Equal(0.9m, discoveries[2].OwnCost.Usd);

    database.Execute($"""
      UPDATE execution_runs SET outcome = 0, working_started_at = NULL WHERE run_id = '{run:D}';
      UPDATE sessions SET completed_working_ms = 1234, working_time_incomplete = 1 WHERE session_id = '{child:D}';
      """); // raw-sql: simulate a completed run with incomplete timing.
    var finished = Assert.Single(store.Sessions.ReadSubagentDiscoveries([child], _ => ModelBucket.Small));
    Assert.Equal(1234, finished.ElapsedMilliseconds);
    Assert.True(finished.DurationIncomplete);
  }

  private static Guid SeedStartedSubagentCall(TemporaryDatabase database, Guid parent, string callId) {
    Guid execution = Guid.NewGuid();
    Guid request = Guid.NewGuid();
    database.Execute($"""
      INSERT INTO execution_runs (session_id, run_id, history_revision, kind, llm_selection_json, outcome)
      VALUES ('{parent:D}', '{execution:D}', 0, 1, 'null', 0);
      INSERT INTO execution_requests (request_id, run_id, response_final, outcome)
      VALUES ('{request:D}', '{execution:D}', 1, 0);
      INSERT INTO execution_tools (run_id, request_id, call_index, call_id, name, started, outcome,
          started_at, ended_at, arguments_json, result_json)
      VALUES ('{execution:D}', '{request:D}', 0, '{callId}', 'subagent', 1, 0,
          '2026-01-01T00:00:00Z', '2026-01-01T00:00:01Z', 'null', 'null');
      """); // raw-sql: seed only the persisted started-call evidence needed by legacy discovery.
    return request;
  }
}
