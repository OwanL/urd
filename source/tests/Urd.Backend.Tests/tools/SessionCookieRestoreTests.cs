using System.Reflection;
using Microsoft.Playwright;
using Urd.Backend.Tests.Support;
using Urd.Core.Security;
using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Tools;

public sealed class SessionCookieRestoreTests {
  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task FailedOrCancelledRestorePreservesProtectedFile(bool cancel) {
    using var profile = new TemporaryDatabase("urd-cookie-restore-fail");
    string path = SessionCookieFile.PathFor(Path.GetDirectoryName(profile.Path)!);
    SessionCookieFile.WriteProtected(path,
        [new("session", "synthetic-secret", "example.com", "/", -1, true, true, "Lax", null)], TestProfileSecrets.Protector);
    string original = await File.ReadAllTextAsync(path);
    var (cookies, _, _) = SessionCookieFile.Read(path, TestProfileSecrets.Protector, allowLegacy: false);
    IBrowserContext context = DispatchProxy.Create<IBrowserContext, CookieContext>();
    using var cancellation = new CancellationTokenSource();
    ((CookieContext)context).OnAdd = () => {
      if (cancel)
        cancellation.Cancel();
      else
        throw new PlaywrightException("Synthetic private cookie must not appear in diagnostics");
    };

    if (cancel)
      await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
          PersistentContext.RestoreSessionCookiesAsync(context, cookies, cancellation.Token));
    else {
      var failure = await Assert.ThrowsAsync<ProfileSecretException>(() =>
          PersistentContext.RestoreSessionCookiesAsync(context, cookies, cancellation.Token));
      Assert.DoesNotContain("Synthetic private cookie", failure.ToString());
    }
    Assert.Equal(original, await File.ReadAllTextAsync(path));
  }

  public class CookieContext : DispatchProxy {
    public Action? OnAdd { get; set; }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) {
      if (targetMethod?.Name != "AddCookiesAsync")
        throw new NotSupportedException(targetMethod?.Name);
      OnAdd?.Invoke();
      return Task.CompletedTask;
    }
  }
}
