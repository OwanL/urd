using Urd.Backend.Tests.Support;
using Urd.Core.Preferences;
using Urd.Core.Storage;
using Xunit;

namespace Urd.Backend.Tests.Storage;

public sealed class HiddenModelsMigrationTests {
  [Theory]
  [InlineData("hidden_models_json")]
  [InlineData("ui_preferences_json")]
  public void Schema57UpgradePreservesPreferencesWhenEitherStepFails(string conflict) {
    using var database = new TemporaryDatabase();
    var favorite = new ModelFavorite(Guid.NewGuid(), "retained");
    database.Seed(store => {
      var preferences = new PreferenceManager(store);
      preferences.SetModelFavorites([favorite]);
      preferences.SetCompactionTriggerTokenCount(4096);
    });
    database.RecreateSchema(57, $"ALTER TABLE preferences ADD COLUMN {conflict} TEXT;");
    database.AssertMigrationFails(57, $"duplicate column name: {conflict}");
    Assert.Equal(4096L, database.Scalar("SELECT compaction_trigger_token_count FROM preferences;")); // raw-sql: saved preference survives rollback
    if (conflict == "ui_preferences_json")
      Assert.Null(database.Scalar("SELECT 1 FROM pragma_table_info('preferences') WHERE name = 'hidden_models_json';")); // raw-sql: first step rolls back too

    database.Execute($"ALTER TABLE preferences DROP COLUMN {conflict};");
    var hidden = new ModelIdentity(favorite.ConnectionId, favorite.ModelId);
    using (UrdStore store = database.OpenCurrent()) {
      var preferences = new PreferenceManager(store);
      UserPreferences saved = preferences.Read();
      Assert.Empty(saved.HiddenModels);
      Assert.Equal(new[] { favorite }, saved.ModelFavorites);
      Assert.Equal(4096, saved.CompactionTriggerTokenCount);
      Assert.Equal(DBNull.Value, database.Scalar("SELECT ui_preferences_json FROM preferences;")); // raw-sql: null default on the retained row
      preferences.SetHiddenModels([hidden], true);
    }

    using UrdStore reopened = UrdStore.Open(database.Path);
    UserPreferences updated = new PreferenceManager(reopened).Read();
    Assert.Equal(hidden, Assert.Single(updated.HiddenModels));
    Assert.Equal(new[] { favorite }, updated.ModelFavorites);
  }
}
