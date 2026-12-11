using Urd.Backend.Tests.Support;
using Urd.Core.Security;
using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Tools;

public sealed class BrowserSessionSecretsTests : IDisposable {
  private const string LegacyCookies = "[{\"name\":\"session\",\"value\":\"synthetic-secret\",\"domain\":\"example.com\",\"path\":\"/\",\"sameSite\":\"Lax\"}]";
  private readonly string root = Directory.CreateTempSubdirectory("urd-cookie-").FullName;
  private string Sidecar => SessionCookieFile.PathFor(root);

  public void Dispose() => Directory.Delete(root, recursive: true);

  [Fact]
  public void MissingSidecarIsNotProtected() {
    Assert.False(BrowserSessionSecrets.HasProtectedCookies(root));
  }

  [Theory]
  [InlineData("[]")]
  [InlineData("[{\"name\":\"session\",\"value\":\"v\",\"domain\":\"example.com\",\"path\":\"/\",\"sameSite\":\"Lax\"}]")]
  public void ValidLegacyCookiesAreNotProtected(string contents) {
    File.WriteAllText(Sidecar, contents);
    Assert.False(BrowserSessionSecrets.HasProtectedCookies(root));
  }

  [Theory]
  [InlineData("urd-secret-v1:AQ==")]
  [InlineData("urd-secret-v1:AAECAw==")]
  public void ProtectedEnvelopeIsRecognizedWithoutDecrypting(string contents) {
    File.WriteAllText(Sidecar, contents);
    Assert.True(BrowserSessionSecrets.HasProtectedCookies(root));
  }

  [Theory]
  [InlineData("")]
  [InlineData("null")]
  [InlineData("{}")]
  [InlineData("[{\"name\":\"session\"}]")]
  [InlineData("urd-secret-v1:")]
  [InlineData("urd-secret-v1:not-base64!")]
  [InlineData("urd-secret-v2:AQ==")]
  public void InvalidOrUnknownDataFailsClosed(string contents) {
    File.WriteAllText(Sidecar, contents);
    var error = Assert.Throws<ProfileSecretException>(() => BrowserSessionSecrets.HasProtectedCookies(root));
    Assert.Equal(ProfileSecretFailure.InvalidData, error.Failure);
  }

  [Fact]
  public void MigrationIsRetryableButPlaintextIsRejectedAfterCutover() {
    File.WriteAllText(Sidecar, LegacyCookies);
    Assert.Throws<ProfileSecretException>(() =>
        BrowserSessionSecrets.ProtectCookies(root, UnavailableProfileSecretProtector.Instance, allowLegacy: true));
    Assert.Equal(LegacyCookies, File.ReadAllText(Sidecar));

    BrowserSessionSecrets.ProtectCookies(root, TestProfileSecrets.Protector, allowLegacy: true);
    string encrypted = File.ReadAllText(Sidecar);
    Assert.DoesNotContain("synthetic-secret", encrypted);
    BrowserSessionSecrets.ProtectCookies(root, TestProfileSecrets.Protector, allowLegacy: true);
    string retried = File.ReadAllText(Sidecar);
    Assert.NotEqual(encrypted, retried);
    BrowserSessionSecrets.ProtectCookies(root, TestProfileSecrets.Protector, allowLegacy: false);
    Assert.Equal(retried, File.ReadAllText(Sidecar));

    File.WriteAllText(Sidecar, "[]");
    Assert.Throws<ProfileSecretException>(() =>
        BrowserSessionSecrets.ProtectCookies(root, TestProfileSecrets.Protector, allowLegacy: false));
    Assert.Equal("[]", File.ReadAllText(Sidecar));
  }

  [Fact]
  public void ProtectedSidecarCanBeRetriedAfterCutoverMarkerWasNotCommitted() {
    var profileId = new Guid("c265b871-80c2-4f45-8c88-491a82c8374b");
    byte[] key = Enumerable.Range(0, 32).Select(value => (byte)value).ToArray();
    File.WriteAllText(Sidecar, LegacyCookies);

    // The sidecar replacement succeeded, but imagine startup stopped before persisting
    // the cutover marker. A later startup must accept the authenticated file idempotently.
    using (var firstStartupProtector = new ProfileSecretProtector(profileId, key))
      BrowserSessionSecrets.ProtectCookies(root, firstStartupProtector, allowLegacy: true);
    string protectedSidecar = File.ReadAllText(Sidecar);
    Assert.StartsWith("urd-secret-v1:", protectedSidecar);
    Assert.DoesNotContain("synthetic-secret", protectedSidecar);

    using var retryProtector = new ProfileSecretProtector(profileId, key);
    BrowserSessionSecrets.ProtectCookies(root, retryProtector, allowLegacy: true);

    Assert.NotEqual(protectedSidecar, File.ReadAllText(Sidecar));
    Assert.Equal("synthetic-secret", Assert.Single(SessionCookieFile.Read(Sidecar, retryProtector).Cookies!).Value);
    Assert.True(BrowserSessionSecrets.HasProtectedCookies(root));
  }

  [Fact]
  public void UnreadableSidecarIsUnavailable() {
    Directory.CreateDirectory(Sidecar);
    var error = Assert.Throws<ProfileSecretException>(() => BrowserSessionSecrets.HasProtectedCookies(root));
    Assert.Equal(ProfileSecretFailure.Unavailable, error.Failure);
  }
}
