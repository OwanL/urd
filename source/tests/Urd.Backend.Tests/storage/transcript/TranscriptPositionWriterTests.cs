using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Urd.Backend.Tests.Support;
using Urd.Core.Execution;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Xunit;

namespace Urd.Backend.Tests.Storage;

public sealed class TranscriptPositionWriterTests {
  [Fact]
  public void PromotionStreamingAndToolHooksMaintainPositionsWithoutDuplicatingRetries() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id, run = Guid.NewGuid();
    var identity = new ExecutionIdentity(session, run, 0);
    UserMessageSubmission first = Input("🙂\0a"), second = Input("");
    Admit(store, session, run, first);
    Admit(store, session, run, second);
    Guid request = store.SessionExecutions.CreateNextRequest(identity)!.RequestId;
    Assert.Equal(0, ReadPositionState(store, session).EntryCount);
    Assert.Equal(0, ReadPositionState(store, session).PositionVersion);
    Assert.True(store.SessionExecutions.StartRequest(identity, request));
    TranscriptPositionWindow users = store.Positions.Locate(session, 0, 0);
    Assert.Equal(new long[] { 262, 256 }, users.Entries.Select(entry => entry.Position.Weight));
    Assert.True(store.SessionExecutions.StartRequest(identity, request));
    Assert.Equal(users.State, ReadPositionState(store, session));
    Assert.Equal(new[] { first.SubmissionId, second.SubmissionId }, new[] { first, second }
        .Select(input => store.Positions.LocateEntry(session, 0,
            new(run, input.SubmissionId, TranscriptEntryKind.User, 0)).Target!.Entry.EntryId));

    Guid output = Guid.NewGuid();
    var firstChunk = new LlmResponseChunk(request, output, 0, "🙂", false);
    Assert.True(store.LlmResponses.Append(identity, firstChunk, out TranscriptTailExtent? firstExtent));
    Assert.Null(firstExtent); // First output creates a row, so a tail patch is not sufficient.
    TranscriptPositionWindow initial = store.Positions.Locate(session, 0, long.MaxValue);
    TranscriptPosition text = initial.Target!;
    Assert.Equal(260, text.Weight);
    Assert.False(store.LlmResponses.Append(identity, firstChunk, out TranscriptTailExtent? rejectedExtent));
    Assert.Null(rejectedExtent);
    Assert.Equal(initial.State, ReadPositionState(store, session));
    Assert.True(store.LlmResponses.Append(identity, new(request, output, 1, "\0x", false), out TranscriptTailExtent? extent));
    Assert.Equal(new TranscriptTailExtent(run, output, 0, 2, 262), extent);
    TranscriptPositionWindow grown = store.Positions.Locate(session, 0, long.MaxValue);
    Assert.Equal(text.Entry, grown.Target!.Entry);
    Assert.Equal(text.Rank, grown.Target.Rank);
    Assert.Equal(text.PrefixWeight, grown.Target.PrefixWeight);
    Assert.Equal(262, grown.Target.Weight);
    Assert.Equal(initial.State.PositionVersion + 1, grown.State.PositionVersion);
    Assert.Equal(initial.State.TotalWeight + 2, grown.State.TotalWeight);
    Assert.Equal(extent!.ThroughSegment, grown.Entries[^1].Descriptor.Text!.AvailableThrough.SegmentIndex);
    Assert.Equal(0, grown.State.HistoryRevision);

    Assert.True(store.LlmResponses.RecordToolCall(identity, request, "call", null));
    TranscriptPositionWindow tool = store.Positions.Locate(session, 0, long.MaxValue);
    Assert.Equal(TranscriptEntryKind.Tool, tool.Target!.Entry.Kind);
    Assert.Equal(256, tool.Target.Weight);
    Assert.True(store.LlmResponses.RecordToolCall(identity, request, "call", "named"));
    Assert.True(store.LlmResponses.RecordToolCall(identity, request, "call", "named"));
    Assert.Equal(tool.State, ReadPositionState(store, session)); // Name does not change the compact-row weight.
    Guid nextText = Guid.NewGuid();
    Assert.True(store.LlmResponses.Append(identity, new(request, nextText, 2, "tail", false)));
    TranscriptPositionWindow beforeFinal = store.Positions.Locate(session, 0, long.MaxValue);
    Assert.True(store.LlmResponses.Append(identity, new(request, nextText, 3, "", true), out TranscriptTailExtent? finalExtent));
    Assert.Null(finalExtent); // Closure/finality requires an authoritative window.
    TranscriptPositionWindow final = store.Positions.Locate(session, 0, long.MaxValue);
    Assert.Equal(beforeFinal.State.TotalWeight, final.State.TotalWeight);
    Assert.True(final.State.PositionVersion > beforeFinal.State.PositionVersion);
    Assert.Equal(4, final.Entries[^1].Descriptor.Text!.AvailableThrough.SegmentIndex);
    var completion = new LlmRequestResult(request, ExecutionOutcome.Completed, ToolCalls: [Call("call"), Call("unobserved")]);
    Assert.True(store.LlmResponses.CompleteRequest(identity, completion));
    TranscriptPositionState completed = ReadPositionState(store, session);
    Assert.Equal(final.State.EntryCount + 1, completed.EntryCount);
    Assert.True(store.LlmResponses.CompleteRequest(identity, completion));
    Assert.Equal(completed, ReadPositionState(store, session));
    AssertPrefixes(store.Positions.Locate(session, 0, long.MaxValue));
  }

  [Fact]
  public void WeightsDependOnSourceBytesNotChunkingAndSurviveReopen() {
    using var database = new TemporaryDatabase();
    Guid session;
    TranscriptPositionState saved;
    using (UrdStore store = TestStore.Open(database)) {
      Guid first = Write(["a🙂\n\0z"]), second = Write(["a", "🙂", "\n", "\0z"]);
      TranscriptPositionWindow whole = store.Positions.Locate(first, 0, long.MaxValue);
      TranscriptPositionWindow split = store.Positions.Locate(second, 0, long.MaxValue);
      Assert.Equal(whole.State.TotalWeight, split.State.TotalWeight);
      Assert.Equal(whole.Target!.Weight, split.Target!.Weight);
      Assert.Equal(256 + Encoding.UTF8.GetByteCount("a🙂\n\0z"), whole.Target.Weight);
      session = second;
      saved = split.State;

      Guid Write(string[] chunks) {
        Guid id = store.Sessions.CreatePrimary(Guid.NewGuid()).Id, run = Guid.NewGuid(), output = Guid.NewGuid();
        var identity = new ExecutionIdentity(id, run, 0);
        Admit(store, id, run, Input("input"));
        Guid request = store.SessionExecutions.CreateNextRequest(identity)!.RequestId;
        Assert.True(store.SessionExecutions.StartRequest(identity, request));
        for (int index = 0; index < chunks.Length; index++)
          Assert.True(store.LlmResponses.Append(identity, new(request, output, index, chunks[index], index == chunks.Length - 1)));
        return id;
      }
    }
    using UrdStore reopened = UrdStore.Open(database.Path);
    Assert.Equal(saved, ReadPositionState(reopened, session));
  }

  [Fact]
  public void PositionFailureRollsBackPromotionAndOutputIncludingCommitFailure() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id, run = Guid.NewGuid(), output = Guid.NewGuid();
    var identity = new ExecutionIdentity(session, run, 0);
    Admit(store, session, run, Input("one"));
    Admit(store, session, run, Input("two"));
    Guid request = store.SessionExecutions.CreateNextRequest(identity)!.RequestId;
    database.Execute("""
      CREATE TRIGGER reject_position BEFORE INSERT ON transcript_positions WHEN NEW.rank = 1
      BEGIN SELECT RAISE(ABORT, 'position rejected'); END;
      """);
    Assert.Throws<SqliteException>(() => store.SessionExecutions.StartRequest(identity, request));
    Assert.Equal(0, ReadPositionState(store, session).EntryCount);
    Assert.Equal(0, ReadPositionState(store, session).PositionVersion);
    Assert.Equal(1L, database.Scalar("SELECT attempt FROM execution_requests;")); // raw-sql: Verify durable request state after a simulated failure.
    Assert.Equal(0L, database.Scalar("SELECT COUNT(*) FROM execution_messages;")); // raw-sql: Verify no history row survived rollback.
    database.Execute("DROP TRIGGER reject_position;");
    Assert.True(store.SessionExecutions.StartRequest(identity, request));
    Assert.True(store.LlmResponses.Append(identity, new(request, output, 0, "a", false)));
    TranscriptPositionState before = ReadPositionState(store, session);
    database.Execute("""
      CREATE TABLE test_parent (id INTEGER PRIMARY KEY);
      CREATE TABLE test_child (parent_id INTEGER REFERENCES test_parent(id) DEFERRABLE INITIALLY DEFERRED);
      CREATE TRIGGER fail_position_commit AFTER UPDATE ON transcript_positions
      BEGIN INSERT INTO test_child VALUES (1); END;
      """);
    Assert.Throws<SqliteException>(() => store.LlmResponses.Append(identity, new(request, output, 1, "b", false)));
    Assert.Equal(before, ReadPositionState(store, session));
    Assert.Single(StoredLlmResponses.Read(database));
    Assert.Equal(1L, database.Scalar("SELECT next_chunk_index FROM execution_requests;")); // raw-sql: Verify the commit failure rolled back the chunk cursor.
    database.Execute("DROP TRIGGER fail_position_commit;");
    Assert.True(store.LlmResponses.Append(identity, new(request, output, 1, "b", false)));
    Assert.Equal(before.TotalWeight + 1, ReadPositionState(store, session).TotalWeight);
  }

  [Fact]
  public void HistoricalWeightWritesFailAtomicallyAndStaleWritersDoNotChangePositions() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id, run = Guid.NewGuid();
    var identity = new ExecutionIdentity(session, run, 0);
    Admit(store, session, run, Input("user"));
    Guid request = store.SessionExecutions.CreateNextRequest(identity)!.RequestId;
    Assert.True(store.SessionExecutions.StartRequest(identity, request));
    Guid output = Guid.NewGuid();
    Assert.True(store.LlmResponses.Append(identity, new(request, output, 0, "a", false)));
    TranscriptPositionWindow before = store.Positions.Locate(session, 0, 0);
    Assert.Throws<SqliteException>(() => database.Execute($"""
      UPDATE execution_messages SET layout_weight = layout_weight + 1
      WHERE session_id = '{session:D}' AND role = 0;
      """));
    Assert.Equal(before.State, ReadPositionState(store, session));
    Assert.Equal(before.Entries[0].Position.Weight,
        store.Positions.Locate(session, 0, 0).Entries[0].Position.Weight);
    database.ForceHistoryRevision(1);
    TranscriptPositionState revised = store.Positions.Locate(session, 1, 0).State;
    Assert.True(revised.PositionVersion > before.State.PositionVersion);
    Assert.Equal(0, revised.EntryCount);
    Assert.False(store.LlmResponses.Append(identity, new(request, output, 1, "b", false)));
    Assert.False(store.LlmResponses.RecordToolCall(identity, request, "stale", null));
    Assert.False(store.SessionExecutions.StartRequest(identity, request));
    Assert.Equal(revised, store.Positions.Locate(session, 1, 0).State);
  }

  [Fact]
  public async Task LocateEntryKeepsStateWeightsAndDescriptorsInOneSnapshotDuringStreaming() {
    using var database = new TemporaryDatabase();
    using UrdStore writer = TestStore.Open(database);
    Guid session = writer.Sessions.CreatePrimary(Guid.NewGuid()).Id, run = Guid.NewGuid(), output = Guid.NewGuid();
    var identity = new ExecutionIdentity(session, run, 0);
    UserMessageSubmission input = Input("u");
    Admit(writer, session, run, input);
    Guid request = writer.SessionExecutions.CreateNextRequest(identity)!.RequestId;
    Assert.True(writer.SessionExecutions.StartRequest(identity, request));
    var prompt = new TranscriptEntryRef(run, input.SubmissionId, TranscriptEntryKind.User, 0);
    using UrdStore reader = UrdStore.Open(database.Path);
    using var start = new ManualResetEventSlim();
    Task appends = Task.Run(() => {
      start.Wait();
      for (int index = 0; index < 128; index++)
        Assert.True(writer.LlmResponses.Append(identity, new(request, output, index, "x", false)));
    });
    start.Set();
    int reads = 0;
    while (!appends.IsCompleted || reads < 50) {
      TranscriptPositionWindow window = reader.Positions.LocateEntry(session, 0, prompt);
      Assert.Equal(prompt, window.Target!.Entry);
      AssertPrefixes(window);
      TranscriptPositionedEntry? text = window.Entries.SingleOrDefault(entry => entry.Position.Entry.Kind == TranscriptEntryKind.Text);
      long chunks = text?.Descriptor.Text!.AvailableThrough.SegmentIndex ?? 0;
      Assert.Equal(chunks + 1, window.State.PositionVersion);
      if (text is not null)
        Assert.Equal(256 + chunks, text.Position.Weight);
      reads++;
    }
    await appends;
    Assert.Equal(129, ReadPositionState(reader, session).PositionVersion);
  }

  private static void AssertPrefixes(TranscriptPositionWindow window) {
    long prefix = 0;
    for (int index = 0; index < window.Entries.Count; index++) {
      TranscriptPosition position = window.Entries[index].Position;
      Assert.Equal(index, position.Rank);
      Assert.Equal(prefix, position.PrefixWeight);
      prefix += position.Weight;
    }
    Assert.Equal(prefix, window.State.TotalWeight);
    Assert.Equal(window.Entries.Count, window.State.EntryCount);
  }

  private static TranscriptPositionState ReadPositionState(UrdStore store, Guid session) => store.Positions.Locate(session, 0, 0).State;
  private static UserMessageSubmission Input(string text) => new(Guid.NewGuid(), 0, text, TestLlmSelection.Default);
  private static void Admit(UrdStore store, Guid session, Guid run, UserMessageSubmission input) =>
      Assert.True(store.UserMessages.Submit(session, 0, input, true, run, run).NewlyAccepted);
  private static LlmToolCall Call(string id) => new(id, "named", JsonSerializer.SerializeToElement(new { }));
}
