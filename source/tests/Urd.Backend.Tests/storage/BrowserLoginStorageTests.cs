using System.Text;
using Urd.Backend.Tests.Support;
using Urd.Core.Security;
using Urd.Core.Storage;
using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Storage;

public sealed class BrowserLoginStorageTests {
  private const string Site = "https://login.example.test";
  private const string HttpSite = "http://login.example.test";
  private const string OtherPort = Site + ":8443";
  private const string HttpOtherPort = HttpSite + ":8443";
  private static readonly BrowserLogin Login = new("synthetic-user", "synthetic-password");

  [Fact]
  public void EncryptsBothFieldsAndPersistsOneLoginPerExactOrigin() {
    using var database = new TemporaryDatabase();
    using (UrdStore store = TestProfileSecrets.Open(database.Path)) {
      Assert.True(store.BrowserLogins.IsAvailable);
      Assert.Null(store.BrowserLogins.Read(Site));
      store.BrowserLogins.Save(Site, Login);
      Assert.True(store.ProfileSecrets.HasProtectedSecrets());
    }
    byte[] payload = Assert.IsType<byte[]>(database.Scalar("SELECT credentials_protected FROM browser_logins;")); // raw-sql: verify the stored envelope
    Assert.DoesNotContain(Login.Username, Encoding.UTF8.GetString(payload));
    Assert.DoesNotContain(Login.Password, Encoding.UTF8.GetString(payload));

    using (UrdStore reopened = TestProfileSecrets.Open(database.Path)) {
      Assert.Equal(Login, reopened.BrowserLogins.Read(Site));
      Assert.Null(reopened.BrowserLogins.Read(OtherPort));
      Assert.Null(reopened.BrowserLogins.Read("https://example.test"));
      var updated = new BrowserLogin("synthetic-user-2", "secret-🐚");
      reopened.BrowserLogins.Save(Site, updated);
      Assert.Equal(updated, reopened.BrowserLogins.Read(Site));
      Assert.True(reopened.BrowserLogins.Forget(Site));
      Assert.False(reopened.BrowserLogins.Forget(Site));
    }
    using UrdStore cleared = TestProfileSecrets.Open(database.Path);
    Assert.Null(cleared.BrowserLogins.Read(Site));
  }

  [Fact]
  public void HttpAndHttpsLoginsCoexistWithoutCrossingOrigins() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestProfileSecrets.Open(database.Path);
    var httpsLogin = new BrowserLogin("https-user", "https-password");
    var httpLogin = new BrowserLogin("http-user", "http-password");
    var httpsPortLogin = new BrowserLogin("https-port-user", "https-port-password");
    var httpPortLogin = new BrowserLogin("http-port-user", "http-port-password");

    store.BrowserLogins.Save(Site, httpsLogin);
    store.BrowserLogins.Save(HttpSite, httpLogin);
    store.BrowserLogins.Save(OtherPort, httpsPortLogin);
    store.BrowserLogins.Save(HttpOtherPort, httpPortLogin);

    Assert.Equal(httpsLogin, store.BrowserLogins.Read(Site));
    Assert.Equal(httpLogin, store.BrowserLogins.Read(HttpSite));
    Assert.Equal(httpsPortLogin, store.BrowserLogins.Read(OtherPort));
    Assert.Equal(httpPortLogin, store.BrowserLogins.Read(HttpOtherPort));
    Assert.True(store.BrowserLogins.Forget(HttpSite));
    Assert.Null(store.BrowserLogins.Read(HttpSite));
    Assert.Equal(httpsLogin, store.BrowserLogins.Read(Site));
  }

  [Fact]
  public void UnavailableProtectorCannotReadReplaceOrDeleteLogins() {
    using var database = new TemporaryDatabase();
    using (UrdStore store = TestProfileSecrets.Open(database.Path))
      store.BrowserLogins.Save(Site, Login);
    using (UrdStore locked = UrdStore.Open(database.Path)) {
      Assert.False(locked.BrowserLogins.IsAvailable);
      Assert.Throws<ProfileSecretException>(() => locked.BrowserLogins.Read(Site));
      Assert.Throws<ProfileSecretException>(() => locked.BrowserLogins.Save(Site, new("other", "secret")));
      Assert.Throws<ProfileSecretException>(() => locked.BrowserLogins.Forget(Site));
    }
    using UrdStore reopened = TestProfileSecrets.Open(database.Path);
    Assert.Equal(Login, reopened.BrowserLogins.Read(Site));
  }

  [Fact]
  public void CredentialsCannotBeMovedToADifferentOrigin() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestProfileSecrets.Open(database.Path);
    store.BrowserLogins.Save(Site, Login);
    string payload = (string)database.Scalar("SELECT hex(credentials_protected) FROM browser_logins;")!; // raw-sql: copy a real protected login
    store.BrowserLogins.Save(OtherPort, new("other", "secret"));
    database.Execute($"UPDATE browser_logins SET credentials_protected = X'{payload}';");
    Assert.Equal(Login, store.BrowserLogins.Read(Site));
    Assert.Equal(ProfileSecretFailure.InvalidData,
        Assert.Throws<ProfileSecretException>(() => store.BrowserLogins.Read(OtherPort)).Failure);
  }

  [Theory]
  [InlineData("ftp://login.example.test")]
  [InlineData("file:///tmp/login")]
  [InlineData("https://login.example.test/path")]
  [InlineData("https://user@login.example.test")]
  public void RejectsNonOrigins(string invalid) {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestProfileSecrets.Open(database.Path);
    Assert.Throws<ArgumentException>(() => store.BrowserLogins.Save(invalid, Login));
    Assert.False(store.ProfileSecrets.HasProtectedSecrets());
  }
}
