using System.Text;
using Urd.Backend.Tests.Support;
using Urd.Core.Security;
using Urd.Core.Storage;
using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Storage;

public sealed class BrowserSiteStorageTests {
  [Fact]
  public void ProtectedSnapshotReopensAndSkipsWritesWhenObservationDoesNotChange() {
    using var database = new TemporaryDatabase();
    const string origin = "https://private.example.invalid";
    Guid request = Guid.NewGuid();

    using (UrdStore store = TestProfileSecrets.Open(database.Path)) {
      Assert.Empty(store.BrowserSites.List());
      store.BrowserSites.Observe(origin, request, SiteEvidence.Visit, null);
      byte[] first = ReadSnapshot(database);
      store.BrowserSites.Observe(origin, request, SiteEvidence.Visit, null);
      Assert.Equal(Convert.ToHexString(first), Convert.ToHexString(ReadSnapshot(database)));

      store.BrowserSites.Observe(origin, null, SiteEvidence.SavedLogin, "Example site");
      Assert.DoesNotContain(origin, Encoding.UTF8.GetString(ReadSnapshot(database)), StringComparison.Ordinal);
      Assert.Equal(new SavedSite(origin, "Example site"), Assert.Single(store.BrowserSites.List()));
      Assert.True(store.ProfileSecrets.HasProtectedSecrets());
    }

    using UrdStore reopened = TestProfileSecrets.Open(database.Path);
    Assert.Equal(new SavedSite(origin, "Example site"), Assert.Single(reopened.BrowserSites.List()));
  }

  [Fact]
  public void LockedWrongKeyAndCorruptSnapshotsFailClosed() {
    using var database = new TemporaryDatabase();
    using (UrdStore store = TestProfileSecrets.Open(database.Path))
      store.BrowserSites.Observe("https://private.example.invalid", null, SiteEvidence.SavedLogin, null);

    using (UrdStore locked = UrdStore.Open(database.Path))
      Assert.Equal(ProfileSecretFailure.Unavailable,
          Assert.Throws<ProfileSecretException>(() => locked.BrowserSites.List()).Failure);

    using var wrongProtector = new ProfileSecretProtector(Guid.NewGuid(), new byte[32]);
    using (UrdStore wrongKey = UrdStore.Open(database.Path, wrongProtector))
      Assert.Equal(ProfileSecretFailure.InvalidData,
          Assert.Throws<ProfileSecretException>(() => wrongKey.BrowserSites.List()).Failure);

    database.Execute("UPDATE browser_sites SET sites_protected = x'00' WHERE singleton = 1;");
    using UrdStore corrupt = TestProfileSecrets.Open(database.Path);
    Assert.Equal(ProfileSecretFailure.InvalidData,
        Assert.Throws<ProfileSecretException>(() => corrupt.BrowserSites.List()).Failure);
  }

  [Fact]
  public void Schema77MigrationCanRetryWithoutLosingProfileData() {
    using var database = new TemporaryDatabase();
    Guid session = database.SeedPrimary();
    database.RecreateSchema(77, "CREATE VIEW browser_sites AS SELECT 'preserved' AS value;");

    database.AssertMigrationFails(77, "browser_sites");
    Assert.Equal("preserved", database.Scalar("SELECT value FROM browser_sites;")); // raw-sql: the conflicting view survived rollback.
    database.Execute("DROP VIEW browser_sites;");

    using UrdStore upgraded = database.OpenCurrent();
    Assert.Equal("table", database.SchemaObjectType("browser_sites"));
    Assert.Equal(session, Assert.Single(upgraded.Sessions.ListPrimaryIds(null).SessionIds));
  }

  private static byte[] ReadSnapshot(TemporaryDatabase database) => Assert.Single(database.ReadRows(
      "SELECT sites_protected FROM browser_sites WHERE singleton = 1;", row => (byte[])row.GetValue(0)));
}
