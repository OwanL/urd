using Microsoft.Data.Sqlite;
using Urd.Backend.Tests.Support;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Xunit;

namespace Urd.Backend.Tests.Storage;

public sealed class TranscriptFoldPositionWriteTests {
  [Fact]
  public void SettlementAppendsPredecessorReductionsAndSurvivesReopen() {
    using var database = new TemporaryDatabase();
    Guid session;
    using (UrdStore store = UrdStore.Open(database.Path)) {
      session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
      TranscriptWorkFixture first = TranscriptWorkFixture.Append(store, session, 2);
      Assert.Empty(ReadPositions(database, session));
      first.Settle(store);
      AssertPositions(database, session, 0, 1);
      TranscriptWorkFixture second = TranscriptWorkFixture.Append(store, session, 5);
      second.Settle(store);
      AssertPositions(database, session, 0, 2);
      TranscriptWorkFixture third = TranscriptWorkFixture.Append(store, session, 3);
      third.Settle(store);
      AssertPositions(database, session, 0, 3);
    }
    using UrdStore reopened = UrdStore.Open(database.Path);
    AssertPositions(database, session, 0, 3);
  }

  [Fact]
  public void LateSettlementRebuildsSuccessorCoordinates() {
    using var database = new TemporaryDatabase();
    using UrdStore store = UrdStore.Open(database.Path);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    Guid other = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    TranscriptWorkFixture first = TranscriptWorkFixture.Append(store, session, 2);
    first.Settle(store);
    // Remove the first publication to model an earlier run settling after a later run.
    database.Execute($"PRAGMA foreign_keys = ON; DELETE FROM transcript_folds WHERE run_id = '{first.Run.ExecutionId:D}';");
    TranscriptWorkFixture second = TranscriptWorkFixture.Append(store, session, 4);
    second.Settle(store);
    TranscriptWorkFixture foreign = TranscriptWorkFixture.Append(store, other, 2);
    foreign.Settle(store);
    FoldPosition[] otherBefore = ReadPositions(database, other);
    AssertPositions(database, session, 0, 1);
    FoldPosition successorBefore = Assert.Single(ReadPositions(database, session));

    using (var connection = new SqliteConnection($"Data Source={database.Path};Pooling=False")) {
      connection.Open();
      using var writer = new Database(connection);
      writer.Write(transaction => {
        TranscriptFoldStorage.RecordSettlement(writer, transaction, session, first.Run.ExecutionId);
        return true;
      });
    }

    AssertPositions(database, session, 0, 2);
    FoldPosition successorAfter = ReadPositions(database, session)[1];
    Assert.True(successorAfter.ClosedRank < successorBefore.ClosedRank);
    Assert.NotEqual(successorBefore.ClosedWeight, successorAfter.ClosedWeight);
    Assert.Equal(otherBefore, ReadPositions(database, other));
  }

  [Fact]
  public void EditRebuildsRetainedPositionsForNewRevisionWithoutTouchingOtherSessions() {
    using var database = new TemporaryDatabase();
    using UrdStore store = UrdStore.Open(database.Path);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    Guid other = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    TranscriptWorkFixture first = TranscriptWorkFixture.Append(store, session, 2);
    first.Settle(store);
    TranscriptWorkFixture second = TranscriptWorkFixture.Append(store, session, 3);
    second.Settle(store);
    TranscriptWorkFixture foreign = TranscriptWorkFixture.Append(store, other, 2);
    foreign.Settle(store);
    FoldPosition[] otherBefore = ReadPositions(database, other);
    TranscriptEntryRef user = store.Positions.LocateFraction(session, 0, 1).Entries
        .Single(entry => entry.Position.Entry.ExecutionId == second.Run.ExecutionId
            && entry.Position.Entry.Kind == TranscriptEntryKind.User).Position.Entry;

    store.MessageEdits.Replace(session, new(Guid.NewGuid(),
        new(second.Run.ExecutionId, user.EntryId, MessageRole.User, 0), "replacement", TestLlmSelection.Default));

    AssertPositions(database, session, 1, 1);
    Assert.Equal(otherBefore, ReadPositions(database, other));
    Assert.Equal(0L, database.Scalar("SELECT COUNT(*) FROM pragma_foreign_key_check;")); // raw-sql: verify edited revision retains valid foreign keys
  }

  [Fact]
  public void RawSuffixRebuildSkipsUnaffectedFoldBaseline() {
    using var database = new TemporaryDatabase();
    using UrdStore store = UrdStore.Open(database.Path);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    TranscriptWorkFixture work = TranscriptWorkFixture.Append(store, session, 2);
    work.Settle(store);
    StoredTranscriptFold earlier = Assert.Single(StoredTranscriptFolds.Read(database));
    TranscriptWorkFixture later = TranscriptWorkFixture.Append(store, session, 2);
    later.Settle(store);
    StoredTranscriptFold laterFold = Assert.Single(StoredTranscriptFolds.Read(database), fold => fold.RunId == later.Run.ExecutionId);
    // Simulate an overlapping run: the earlier opener has the latest answer.
    Guid moved = Guid.NewGuid();
    database.Execute($"""
      INSERT INTO execution_messages (session_id, history_revision, run_id, role, message_id, request_id)
      SELECT session_id, history_revision, run_id, role, '{moved:D}', request_id
      FROM execution_messages WHERE ordinal = {earlier.AnswerEntryOrdinal};
      UPDATE transcript_folds SET answer_entry_ordinal = last_insert_rowid()
      WHERE run_id = '{earlier.RunId:D}';
      """);
    long lastAnswer = Assert.Single(StoredTranscriptFolds.Read(database), fold => fold.RunId == earlier.RunId).AnswerEntryOrdinal;
    Assert.True(lastAnswer > laterFold.AnswerEntryOrdinal);
    database.Execute("""
      CREATE TRIGGER reject_fold_rebuild BEFORE DELETE ON transcript_fold_positions
      BEGIN SELECT RAISE(ABORT, 'fold baseline rebuilt'); END;
      """);
    using var connection = new SqliteConnection($"Data Source={database.Path};Pooling=False");
    connection.Open();
    using var writer = new Database(connection);
    writer.Write(transaction => {
      TranscriptFoldPositions.RebuildAffected(writer, transaction, session, 0, lastAnswer + 1);
      return true;
    });
    Assert.Throws<SqliteException>(() => writer.Write(transaction => {
      TranscriptFoldPositions.RebuildAffected(writer, transaction, session, 0, lastAnswer);
      return true;
    }));
  }

  private static void AssertPositions(TemporaryDatabase database, Guid session, long revision, int count) {
    FoldPosition[] rows = ReadPositions(database, session);
    Assert.Equal(count, rows.Length);
    long rankReduction = 0, weightReduction = 0;
    foreach (FoldPosition row in rows) {
      Assert.Equal(revision, row.Revision);
      Assert.Equal(row.RawRank - rankReduction, row.ClosedRank);
      Assert.Equal(row.RawWeight - weightReduction, row.ClosedWeight);
      Assert.Equal(row.AnswerRank - row.RawRank - 1, row.RankReduction);
      Assert.Equal(row.AnswerWeight - row.RawWeight - 256, row.WeightReduction);
      rankReduction += row.RankReduction;
      weightReduction += row.WeightReduction;
    }
  }

  private static FoldPosition[] ReadPositions(TemporaryDatabase database, Guid session) => [.. database.ReadRows($"""
    SELECT p.history_revision, p.closed_rank, p.closed_weight, p.rank_reduction, p.weight_reduction,
        start.rank, start.prefix_weight, answer.rank, answer.prefix_weight
    FROM transcript_fold_positions p
    JOIN transcript_folds f ON f.first_entry_ordinal = p.first_entry_ordinal
    JOIN transcript_positions start ON start.entry_ordinal = f.first_entry_ordinal
    JOIN transcript_positions answer ON answer.entry_ordinal = f.answer_entry_ordinal
    WHERE p.session_id = '{session:D}' ORDER BY p.first_entry_ordinal;
    """, reader => new FoldPosition(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2),
        reader.GetInt64(3), reader.GetInt64(4), reader.GetInt64(5), reader.GetInt64(6),
        reader.GetInt64(7), reader.GetInt64(8)))];

  private sealed record FoldPosition(long Revision, long ClosedRank, long ClosedWeight, long RankReduction,
      long WeightReduction, long RawRank, long RawWeight, long AnswerRank, long AnswerWeight);
}
