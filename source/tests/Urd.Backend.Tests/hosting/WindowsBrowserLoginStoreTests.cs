using System.Runtime.Versioning;
using Urd.Core.Tools;
using Urd.Server;
using Xunit;

namespace Urd.Backend.Tests.Hosting;

public sealed class WindowsBrowserLoginStoreTests {
  [Fact]
  [SupportedOSPlatform("windows")]
  public void PersistsAndIsolatesLoginsAndForgetsThem() {
    if (!OperatingSystem.IsWindows())
      return;

    string root = Path.Combine(Path.GetTempPath(), "urd-browser-login-test-" + Guid.NewGuid().ToString("N"));
    var store = new WindowsBrowserLoginStore(root);
    var otherProfile = new WindowsBrowserLoginStore(root + "-other");
    const string origin = "https://example.test";
    const string httpOrigin = "http://example.test";
    const string otherOrigin = "https://other.example.test";
    try {
      Assert.Null(store.Read(origin));
      store.Save(origin, new BrowserLogin("dummy-user", "dummy-password"));
      Assert.Equal(new BrowserLogin("dummy-user", "dummy-password"), new WindowsBrowserLoginStore(root).Read("HTTPS://EXAMPLE.TEST:443/"));
      var httpLogin = new BrowserLogin("dummy-http-user", "dummy-http-password");
      store.Save(httpOrigin, httpLogin);
      Assert.Equal(httpLogin, new WindowsBrowserLoginStore(root).Read("HTTP://EXAMPLE.TEST:80/"));
      Assert.Equal(new BrowserLogin("dummy-user", "dummy-password"), store.Read(origin));
      Assert.Null(store.Read(otherOrigin));
      Assert.Null(otherProfile.Read(origin));
      Assert.Null(otherProfile.Read(httpOrigin));
      Assert.Throws<ArgumentException>(() => store.Read("ftp://example.test"));

      store.Save(origin, new BrowserLogin("another-dummy-user", "another-dummy-password"));
      Assert.Equal(new BrowserLogin("another-dummy-user", "another-dummy-password"), store.Read(origin));
      Assert.True(store.Forget(httpOrigin));
      Assert.Equal(new BrowserLogin("another-dummy-user", "another-dummy-password"), store.Read(origin));
      Assert.Null(store.Read(httpOrigin));
      Assert.True(store.Forget(origin));
      Assert.False(store.Forget(origin));
      Assert.Null(store.Read(origin));
      Assert.DoesNotContain("dummy-password", new BrowserLogin("dummy-user", "dummy-password").ToString());
    } finally {
      store.Forget(origin);
      store.Forget(httpOrigin);
    }
  }
}
