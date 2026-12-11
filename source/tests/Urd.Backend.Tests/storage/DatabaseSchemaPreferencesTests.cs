using Urd.Backend.Tests.Support;
using Urd.Core.Preferences;
using Urd.Core.Storage;
using Xunit;

namespace Urd.Backend.Tests.Storage;

public sealed class DatabaseSchemaPreferencesTests {
  private const int SavedThreshold = 4096;

  [Fact]
  public void FreshPreferencesHaveDefaultsAndConstraints() {
    using var database = new TemporaryDatabase();
    database.Seed();
    database.Execute("INSERT INTO preferences (singleton) VALUES (1);");
    Assert.Equal(0L, database.Scalar("SELECT lan_hosting_enabled FROM preferences;")); // raw-sql: default is disabled
    Assert.Equal(4L, database.Scalar("SELECT max_subagent_depth FROM preferences;")); // raw-sql: fresh depth default
    AssertNullableText(database, "model_favorites_json");
    AssertNullableText(database, "ui_preferences_json");
    database.AssertColumn("model_settings", "family_explicit", "INTEGER", required: true);
    Assert.Equal("1", database.Scalar("SELECT dflt_value FROM pragma_table_info('model_settings') WHERE name = 'family_explicit';")); // raw-sql: manual settings default to explicit
    Assert.Contains("family_explicit IN (0, 1)", database.SchemaSql("model_settings"), StringComparison.Ordinal);
    database.Execute("UPDATE preferences SET max_subagent_depth = 0; UPDATE preferences SET max_subagent_depth = 2147483647;");
    AssertDepthConstraints(database);
    AssertLanConstraints(database);
  }

  [Fact]
  public void CompactionTriggerPreferenceIsNullablePositiveInt32() {
    using var database = new TemporaryDatabase();
    database.Seed();
    const string column = "compaction_trigger_token_count";
    database.AssertColumn("preferences", column, "INTEGER", required: false);
    database.Execute($"INSERT INTO preferences (singleton, {column}) VALUES (1, 2147483647);");
    RejectValues(database, column, "0", "-1", "2147483648");
    Assert.Equal((long)int.MaxValue, ReadPreference(database, column));
    database.Execute($"UPDATE preferences SET {column} = NULL;");
    Assert.Equal(DBNull.Value, ReadPreference(database, column));
  }

  [Theory]
  [InlineData(39, "lan_hosting_enabled", "INTEGER NOT NULL DEFAULT 0")]
  [InlineData(44, "max_subagent_depth", "TEXT")]
  [InlineData(47, "model_favorites_json", "INTEGER")]
  [InlineData(58, "ui_preferences_json", "TEXT")]
  public void AddedPreferenceColumnsPreserveDataOnFailureAndRetry(int schema, string column, string conflict) {
    using var database = new TemporaryDatabase();
    var session = Guid.NewGuid();
    database.Seed(store => {
      store.Sessions.CreatePrimary(session);
      new PreferenceManager(store).SetCompactionTriggerTokenCount(SavedThreshold);
    });
    database.RecreateSchema(schema, $"ALTER TABLE preferences ADD COLUMN {column} {conflict};");

    database.AssertMigrationFails(schema, $"duplicate column name: {column}");
    Assert.Equal((long)SavedThreshold, ReadPreference(database, "compaction_trigger_token_count"));
    Assert.Equal(session.ToString("D"), database.Scalar("SELECT session_id FROM sessions;")); // raw-sql: rollback preserves sessions
    database.AssertColumn("preferences", column, conflict.Split(' ')[0], required: schema == 39);
    database.Execute($"ALTER TABLE preferences DROP COLUMN {column};");

    using UrdStore upgraded = database.OpenCurrent();
    UserPreferences saved = new PreferenceManager(upgraded).Read();
    Assert.Equal(SavedThreshold, saved.CompactionTriggerTokenCount);
    Assert.Equal(session, Assert.Single(upgraded.Sessions.ListPrimaryIds(null).SessionIds));
    switch (schema) {
      case 39:
        Assert.Equal(0L, ReadPreference(database, column));
        AssertLanConstraints(database);
        break;
      case 44:
        Assert.Equal(4, saved.MaxSubagentDepth);
        AssertDepthConstraints(database);
        break;
      case 47:
        AssertNullableText(database, column);
        database.Execute("UPDATE preferences SET model_favorites_json = '[\"model\"]';");
        Assert.Equal("[\"model\"]", ReadPreference(database, column));
        break;
      case 58:
        AssertNullableText(database, column);
        break;
    }
  }

  [Fact]
  public void Schema42UpgradeDefaultsSourceIgnoresAndPreservesPreferencesAfterFailure() {
    using var database = new TemporaryDatabase();
    database.Seed(store => {
      var preferences = new PreferenceManager(store);
      preferences.SetLanHostingEnabled(true);
      preferences.SetCompactionTriggerTokenCount(SavedThreshold);
    });
    database.RecreateSchema(42, "ALTER TABLE preferences ADD COLUMN source_ignores_json TEXT;");
    database.AssertMigrationFails(42, "duplicate column name: source_ignores_json");
    database.Execute("ALTER TABLE preferences DROP COLUMN source_ignores_json;");

    using UrdStore upgraded = database.OpenCurrent();
    Assert.Equal(DBNull.Value, ReadPreference(database, "source_ignores_json"));
    UserPreferences saved = new PreferenceManager(upgraded).Read();
    Assert.True(saved.LanHostingEnabled);
    Assert.Equal(SavedThreshold, saved.CompactionTriggerTokenCount);
    Assert.Empty(saved.SourceIgnores.Instructions);
    Assert.Empty(saved.SourceIgnores.Skills);
    Assert.Equal(new[] { "CLAUDE.md", "GEMINI.md" }, saved.SourceIgnores.Filenames);
  }

  private static object? ReadPreference(TemporaryDatabase database, string column) =>
      database.Scalar($"SELECT {column} FROM preferences;"); // raw-sql: inspect stored defaults independently of application fallback values

  private static void AssertNullableText(TemporaryDatabase database, string column) {
    database.AssertColumn("preferences", column, "TEXT", required: false);
    Assert.Equal(DBNull.Value, ReadPreference(database, column));
  }

  private static void AssertLanConstraints(TemporaryDatabase database) => RejectValues(database, "lan_hosting_enabled", "2", "NULL");

  private static void AssertDepthConstraints(TemporaryDatabase database) =>
      RejectValues(database, "max_subagent_depth", "-1", "2147483648", "NULL");

  private static void RejectValues(TemporaryDatabase database, string column, params string[] values) =>
      database.AssertConstraintsReject([.. values.Select(value => $"UPDATE preferences SET {column} = {value};")]);
}
