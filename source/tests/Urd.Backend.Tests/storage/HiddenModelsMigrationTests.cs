using Microsoft.Data.Sqlite;
using Urd.Backend.Tests.Support;
using Urd.Core.Preferences;
using Urd.Core.Storage;
using Xunit;

namespace Urd.Backend.Tests.Storage;

public sealed class HiddenModelsMigrationTests {
  [Fact]
  public void Schema57UpgradePreservesPreferencesAndCanRecoverFromFailure() {
    using var database = new TemporaryDatabase();
    var favorite = new ModelFavorite(Guid.NewGuid(), "retained");
    using (UrdStore store = UrdStore.Open(database.Path)) {
      var preferences = new PreferenceManager(store);
      preferences.SetModelFavorites([favorite]);
      preferences.SetCompactionTriggerTokenCount(4096);
    }

    // Leave the new column in place to force the schema 57 migration to fail.
    database.Execute("PRAGMA user_version = 57;");
    Assert.Throws<SqliteException>(() => UrdStore.Open(database.Path).Dispose());
    Assert.Equal(57L, database.Scalar("PRAGMA user_version;")); // raw-sql: failed upgrade must retain its input version
    Assert.Equal(4096L, database.Scalar("SELECT compaction_trigger_token_count FROM preferences WHERE singleton = 1;")); // raw-sql: failure must retain existing preferences

    database.Execute("ALTER TABLE preferences DROP COLUMN hidden_models_json;");
    using (UrdStore store = UrdStore.Open(database.Path)) {
      var preferences = new PreferenceManager(store);
      Assert.Equal(58L, database.Scalar("PRAGMA user_version;")); // raw-sql: retry must advance the original profile
      Assert.Empty(preferences.Read().HiddenModels);
      Assert.Equal(new[] { favorite }, preferences.Read().ModelFavorites);
      Assert.Equal(4096, preferences.Read().CompactionTriggerTokenCount);
      preferences.SetHiddenModels([new(favorite.ConnectionId, favorite.ModelId)], true);
    }

    using UrdStore reopened = UrdStore.Open(database.Path);
    Assert.Equal(new ModelIdentity(favorite.ConnectionId, favorite.ModelId),
        Assert.Single(new PreferenceManager(reopened).Read().HiddenModels));
    Assert.Equal(new[] { favorite }, new PreferenceManager(reopened).Read().ModelFavorites);
  }
}
