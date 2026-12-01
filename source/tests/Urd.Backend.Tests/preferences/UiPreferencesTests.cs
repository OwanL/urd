using Microsoft.Data.Sqlite;
using Urd.Backend.Tests.Support;
using Urd.Core.Preferences;
using Urd.Core.Storage;
using Xunit;

namespace Urd.Backend.Tests.Preferences;

public sealed class UiPreferencesTests {
  [Fact]
  public void DefaultsAndPartialUpdatesPersistAcrossReopenAndOtherPreferenceChanges() {
    using var database = new TemporaryDatabase();
    using (UrdStore store = UrdStore.Open(database.Path)) {
      var preferences = new PreferenceManager(store);
      Assert.Equal(new UiPreferences(null, null), preferences.Read().Ui);
      Assert.Throws<ArgumentException>(() => preferences.SetUi(null, null));
      preferences.SetUi(true, null);
      Assert.Equal(new UiPreferences(true, null), preferences.Read().Ui);
      preferences.SetCompactionTriggerTokenCount(4096);
    }

    using (UrdStore store = UrdStore.Open(database.Path)) {
      var preferences = new PreferenceManager(store);
      Assert.Equal(new UiPreferences(true, null), preferences.Read().Ui);
      Assert.Equal(4096, preferences.Read().CompactionTriggerTokenCount);
      preferences.SetUi(null, false);
      Assert.Equal(new UiPreferences(true, false), preferences.Read().Ui);
      preferences.SetUi(false, null);
      Assert.Equal(new UiPreferences(false, false), preferences.Read().Ui);
    }

    using UrdStore reopened = UrdStore.Open(database.Path);
    var saved = new PreferenceManager(reopened);
    Assert.Equal(new UiPreferences(false, false), saved.Read().Ui);
    Assert.Equal(4096, saved.Read().CompactionTriggerTokenCount);
  }

  [Fact]
  public async Task ConcurrentPartialUpdatesDoNotLoseEitherFlag() {
    using var database = new TemporaryDatabase();
    using (UrdStore store = UrdStore.Open(database.Path)) {
      var first = new PreferenceManager(store);
      var second = new PreferenceManager(store);
      await Task.WhenAll(
          Task.Run(() => first.SetUi(true, null)),
          Task.Run(() => second.SetUi(null, false)));
      Assert.Equal(new UiPreferences(true, false), first.Read().Ui);
      Assert.Equal(new UiPreferences(true, false), second.Read().Ui);
    }

    using UrdStore reopened = UrdStore.Open(database.Path);
    Assert.Equal(new UiPreferences(true, false), new PreferenceManager(reopened).Read().Ui);
  }

  [Fact]
  public void FailedWriteDoesNotPublishUiChanges() {
    using var database = new TemporaryDatabase();
    using UrdStore store = UrdStore.Open(database.Path);
    var first = new PreferenceManager(store);
    var second = new PreferenceManager(store);
    first.SetUi(true, false);
    database.Execute("""
      CREATE TRIGGER fail_ui_preferences BEFORE UPDATE ON preferences
      BEGIN SELECT RAISE(ABORT, 'Injected preference write failure'); END;
      """);
    Assert.Throws<SqliteException>(() => first.SetUi(false, true));
    Assert.Equal(new UiPreferences(true, false), second.Read().Ui);
  }
}
