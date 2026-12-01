using Microsoft.Data.Sqlite;
using Urd.Backend.Tests.Support;
using Urd.Core.Preferences;
using Urd.Core.Storage;
using Xunit;

namespace Urd.Backend.Tests.Preferences;

public sealed class HiddenModelsTests {
  [Fact]
  public void HiddenModelsAreAtomicIndependentAndPersistForDisconnectedProviders() {
    using var database = new TemporaryDatabase();
    var first = new ModelIdentity(Guid.NewGuid(), "first");
    var second = new ModelIdentity(Guid.NewGuid(), "second");
    var favorite = new ModelFavorite(first.ConnectionId, first.ModelId);
    using (UrdStore store = UrdStore.Open(database.Path)) {
      var preferences = new PreferenceManager(store);
      var other = new PreferenceManager(store);
      Assert.Empty(preferences.Read().HiddenModels);
      preferences.SetModelFavorites([favorite]);
      preferences.SetHiddenModels([first, second, first], true);
      Assert.Equal(2, other.Read().HiddenModels.Count);
      Assert.Contains(first, other.Read().HiddenModels);
      Assert.Contains(second, other.Read().HiddenModels);
      Assert.Throws<ArgumentException>(() => preferences.SetHiddenModels([first, new(Guid.Empty, "model")], false));
      Assert.Throws<ArgumentException>(() => preferences.SetHiddenModels([first, new(Guid.NewGuid(), " ")], false));
      Assert.Throws<ArgumentException>(() => preferences.SetHiddenModels([first, null!], false));
      Assert.Contains(first, preferences.Read().HiddenModels);
      Assert.Contains(second, preferences.Read().HiddenModels);
      Assert.Equal(new[] { favorite }, preferences.Read().ModelFavorites);
      preferences.SetHiddenModels([first], false);
      Assert.Equal(second, Assert.Single(preferences.Read().HiddenModels));
    }

    using (UrdStore store = UrdStore.Open(database.Path)) {
      var preferences = new PreferenceManager(store);
      Assert.Equal(second, Assert.Single(preferences.Read().HiddenModels));
      Assert.Equal(new[] { favorite }, preferences.Read().ModelFavorites);
      database.Execute("""
        CREATE TRIGGER fail_hidden_preferences BEFORE UPDATE ON preferences
        BEGIN SELECT RAISE(ABORT, 'Injected preference write failure'); END;
        """);
      Assert.Throws<SqliteException>(() => preferences.SetHiddenModels([second], false));
      Assert.Equal(second, Assert.Single(preferences.Read().HiddenModels));
    }
  }
}
