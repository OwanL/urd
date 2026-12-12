using Microsoft.Data.Sqlite;
using Urd.Backend.Tests.Support;
using Urd.Core.Storage;
using Xunit;

namespace Urd.Backend.Tests.Storage;

public sealed class TranscriptFoldPositionMigrationTests {
  [Fact]
  public void Schema61RollbackRetryAndReopenPreserveFoldsAndBackfillPositions() {
    using var database = new TemporaryDatabase();
    Guid session, other;
    using (UrdStore store = TestStore.Open(database)) {
      session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
      other = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
      TranscriptWorkFixture.Append(store, session, 2).Settle(store, 123);
      TranscriptWorkFixture.Append(store, other, 3).Settle(store, 456);
      TranscriptWorkFixture.Append(store, session, 4).Settle(store, 789);
    }

    List<StoredTranscriptFold> folds = StoredTranscriptFolds.Read(database);
    Assert.Equal(3, folds.Count);
    List<FoldPosition> expected = ExpectedPositions(database);
    Assert.Equal(3, expected.Count);
    Assert.Equal(expected, ReadPositions(database));

    // Reconstruct schema 61 and force failure after the new table is created.
    database.RemoveMarkdownImageDimensions();
    database.RemovePromptQueueSchema();
    database.RemoveUsageRollupSchema();
    database.Execute("""
      DROP TABLE transcript_fold_positions;
      CREATE TABLE migration_witness (value TEXT NOT NULL);
      INSERT INTO migration_witness VALUES ('retained');
      CREATE INDEX transcript_fold_positions_weight ON migration_witness(value);
      PRAGMA user_version = 61;
      """);
    SqliteException failure = Assert.Throws<SqliteException>(() => UrdStore.Open(database.Path));
    Assert.Contains("transcript_fold_positions_weight", failure.Message, StringComparison.Ordinal);
    Assert.Equal(61L, database.Scalar("PRAGMA user_version;")); // raw-sql: failed migration retains schema 61
    Assert.Null(database.Scalar("SELECT name FROM sqlite_schema WHERE name = 'transcript_fold_positions';")); // raw-sql: table creation rolled back
    Assert.Null(database.Scalar("SELECT name FROM sqlite_schema WHERE name = 'transcript_fold_positions_rank';")); // raw-sql: earlier index creation rolled back
    Assert.Equal("retained", database.Scalar("SELECT value FROM migration_witness;")); // raw-sql: obstruction and its data survive rollback
    Assert.Equal(folds, StoredTranscriptFolds.Read(database));
    Assert.Equal(expected, ExpectedPositions(database));

    database.Execute("DROP INDEX transcript_fold_positions_weight;");
    using (UrdStore upgraded = UrdStore.Open(database.Path)) {
      Assert.Equal(TemporaryDatabase.CurrentSchemaVersion, database.Scalar("PRAGMA user_version;")); // raw-sql: retry advances the original database
      Assert.Equal(folds, StoredTranscriptFolds.Read(database));
      Assert.Equal(expected, ReadPositions(database));
      Assert.Equal(0L, database.Scalar("SELECT COUNT(*) FROM pragma_foreign_key_check;")); // raw-sql: migrated relationships remain valid
    }
    using UrdStore reopened = UrdStore.Open(database.Path);
    Assert.Equal(folds, StoredTranscriptFolds.Read(database));
    Assert.Equal(expected, ReadPositions(database));
  }

  [Fact]
  public void MissingRawBoundFailsMigrationWithoutLosingSchema61Data() {
    using var database = new TemporaryDatabase();
    using (UrdStore store = TestStore.Open(database)) {
      Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
      TranscriptWorkFixture.Append(store, session, 2).Settle(store);
    }
    database.RemoveMarkdownImageDimensions();
    database.RemovePromptQueueSchema();
    database.RemoveUsageRollupSchema();
    database.Execute("""
      DROP TABLE transcript_fold_positions;
      DELETE FROM transcript_positions WHERE entry_ordinal = (SELECT answer_entry_ordinal FROM transcript_folds LIMIT 1);
      PRAGMA user_version = 61;
      """);
    Assert.Throws<SqliteException>(() => UrdStore.Open(database.Path));
    Assert.Equal(61L, database.Scalar("PRAGMA user_version;")); // raw-sql: missing bound retains schema 61
    Assert.Single(StoredTranscriptFolds.Read(database));
    Assert.Null(database.Scalar("SELECT name FROM sqlite_schema WHERE name = 'transcript_fold_positions';")); // raw-sql: table creation rolled back
  }

  [Fact]
  public void Schema67ReplacesSuffixFoldsWithoutRewritingTranscriptEntries() {
    using var database = new TemporaryDatabase();
    Guid session;
    TranscriptWorkFixture turn;
    using (UrdStore store = TestStore.Open(database)) {
      session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
      turn = TranscriptWorkFixture.Append(store, session, 2);
      turn.Settle(store, 123);
    }

    // Reconstruct a legacy suffix with a worker between ordinary calls.
    database.RemovePromptQueueSchema();
    database.Execute("""
      DROP TABLE transcript_fold_positions;
      DELETE FROM transcript_folds;
      UPDATE execution_messages SET tool_name = 'subagent'
      WHERE ordinal = (SELECT min(ordinal) FROM execution_messages WHERE role = 2);
      PRAGMA user_version = 66;
      """ + TranscriptFoldStorage.LegacyBackfill + TranscriptFoldPositions.LegacySchema
        + TranscriptFoldPositions.LegacyBackfill);
    StoredTranscriptFold prior = Assert.Single(StoredTranscriptFolds.Read(database));
    database.Execute("""
      CREATE TRIGGER reject_turn_folds BEFORE UPDATE OF position_version ON sessions
      BEGIN SELECT RAISE(ABORT, 'reject turn folds'); END;
      """);
    Assert.Throws<SqliteException>(() => UrdStore.Open(database.Path));
    Assert.Equal(66L, database.Scalar("PRAGMA user_version;")); // raw-sql: failed upgrade retains schema 66
    Assert.Equal(prior, Assert.Single(StoredTranscriptFolds.Read(database)));

    database.Execute("DROP TRIGGER reject_turn_folds;");
    using UrdStore reopened = UrdStore.Open(database.Path);
    Assert.Equal(TemporaryDatabase.CurrentSchemaVersion, database.Scalar("PRAGMA user_version;")); // raw-sql: retry upgrades
    var folded = reopened.Positions.LocateFraction(session, 0, 1, new HashSet<Guid>());
    Assert.Equal(turn.First, Assert.Single(folded.Entries, row => row.Work is { First: true }).Position.Entry);
    Assert.Equal(turn.Answer, folded.Target!.Entry);
    Assert.Equal(3, folded.State.EntryCount);
    Assert.Equal(0L, database.Scalar("SELECT COUNT(*) FROM pragma_foreign_key_check;")); // raw-sql: rebuilt indexes retain valid references
  }

  [Fact]
  public void Schema73RebuildRollsBackAndRetriesWithoutLosingFolds() {
    using var database = new TemporaryDatabase();
    Guid session, untouched;
    using (UrdStore store = TestStore.Open(database)) {
      session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
      untouched = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
      TranscriptWorkFixture.Append(store, untouched, 2).Settle(store);
      TranscriptWorkFixture.AppendWithAgentQuestion(store, session).Turn.Settle(store);
    }

    List<StoredTranscriptFold> folds = StoredTranscriptFolds.Read(database);
    List<FoldPosition> rebuilt = ReadPositions(database);
    Assert.Single(rebuilt, position => string.Equals(position.Session, session.ToString("D"), StringComparison.OrdinalIgnoreCase));
    List<(long Ordinal, long Role, string Message)> messages = database.ReadRows(
        "SELECT ordinal, role, message_id FROM execution_messages ORDER BY ordinal;",
        row => (row.GetInt64(0), row.GetInt64(1), row.GetString(2)));
    long version = PositionVersion(session), untouchedVersion = PositionVersion(untouched);
    // Reconstruct schema 73's index, which split the fold around the presented question.
    database.Execute("DELETE FROM transcript_fold_positions;" + TranscriptFoldPositions.LegacyDisjointBackfill + """
      PRAGMA user_version = 73;
      CREATE TRIGGER reject_position_invalidation BEFORE UPDATE OF position_version ON sessions
      BEGIN SELECT RAISE(ABORT, 'reject position invalidation'); END;
      """);
    List<FoldPosition> prior = ReadPositions(database);
    Assert.Equal(2, prior.Count(position => string.Equals(position.Session, session.ToString("D"), StringComparison.OrdinalIgnoreCase)));
    SqliteException error = Assert.Throws<SqliteException>(() => UrdStore.Open(database.Path));
    Assert.Contains("reject position invalidation", error.Message, StringComparison.Ordinal);
    Assert.Equal(73L, database.Scalar("PRAGMA user_version;")); // raw-sql: the entire rebuild rolls back
    Assert.Equal(prior, ReadPositions(database));
    Assert.Equal(folds, StoredTranscriptFolds.Read(database));
    Assert.Equal(messages, database.ReadRows("SELECT ordinal, role, message_id FROM execution_messages ORDER BY ordinal;",
        row => (row.GetInt64(0), row.GetInt64(1), row.GetString(2))));
    Assert.Equal(version, PositionVersion(session));

    database.Execute("DROP TRIGGER reject_position_invalidation;");
    using (UrdStore upgraded = UrdStore.Open(database.Path)) {
      Assert.Equal(TemporaryDatabase.CurrentSchemaVersion, database.Scalar("PRAGMA user_version;")); // raw-sql: verify the schema migration committed
      Assert.Equal(rebuilt, ReadPositions(database));
      Assert.Equal(folds, StoredTranscriptFolds.Read(database));
      Assert.Equal(messages, database.ReadRows("SELECT ordinal, role, message_id FROM execution_messages ORDER BY ordinal;",
          row => (row.GetInt64(0), row.GetInt64(1), row.GetString(2))));
      Assert.Equal(version + 1, PositionVersion(session));
      Assert.Equal(untouchedVersion, PositionVersion(untouched));
      Assert.Equal(0L, database.Scalar("SELECT COUNT(*) FROM pragma_foreign_key_check;")); // raw-sql: verify rebuilt index references
    }
    using UrdStore reopened = UrdStore.Open(database.Path);
    Assert.Equal(rebuilt, ReadPositions(database));
    Assert.Equal(version + 1, PositionVersion(session));

    long PositionVersion(Guid id) => StoredSessions.Read(database).Single(row => row.Id == id).PositionVersion;
  }

  private static List<FoldPosition> ExpectedPositions(TemporaryDatabase database) {
    List<RawFold> raw = database.ReadRows("""
      SELECT f.first_entry_ordinal, f.session_id, f.history_revision, start.rank, start.prefix_weight,
          answer.rank, answer.prefix_weight
      FROM transcript_folds f
      JOIN transcript_positions start ON start.entry_ordinal = f.first_entry_ordinal
      JOIN transcript_positions answer ON answer.entry_ordinal = f.answer_entry_ordinal
      ORDER BY f.first_entry_ordinal;
      """, row => new RawFold(row.GetInt64(0), row.GetString(1), row.GetInt64(2), row.GetInt64(3),
          row.GetInt64(4), row.GetInt64(5), row.GetInt64(6)));
    var reductions = new Dictionary<(string Session, long Revision), (long Rank, long Weight)>();
    var result = new List<FoldPosition>();
    foreach (RawFold fold in raw) {
      var key = (fold.Session, fold.Revision);
      var prior = reductions.GetValueOrDefault(key);
      long rankReduction = fold.AnswerRank - fold.Rank - 1;
      long weightReduction = fold.AnswerWeight - fold.Weight - 256;
      result.Add(new(fold.First, fold.Session, fold.Revision, fold.Rank - prior.Rank,
          fold.Weight - prior.Weight, rankReduction, weightReduction));
      reductions[key] = (prior.Rank + rankReduction, prior.Weight + weightReduction);
    }
    return result;
  }

  private static List<FoldPosition> ReadPositions(TemporaryDatabase database) => database.ReadRows("""
      SELECT first_entry_ordinal, session_id, history_revision, closed_rank, closed_weight, rank_reduction, weight_reduction
      FROM transcript_fold_positions ORDER BY first_entry_ordinal;
      """, row => new FoldPosition(row.GetInt64(0), row.GetString(1), row.GetInt64(2), row.GetInt64(3),
          row.GetInt64(4), row.GetInt64(5), row.GetInt64(6)));

  private sealed record RawFold(long First, string Session, long Revision, long Rank, long Weight, long AnswerRank, long AnswerWeight);
  private sealed record FoldPosition(long First, string Session, long Revision, long Rank, long Weight, long RankReduction, long WeightReduction);
}
