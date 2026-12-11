using Urd.Backend.Tests.Support;
using Urd.Core.Security;
using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Tools;

public sealed class BrowserSessionSecretsTests {
  [Fact]
  public void MissingSidecarIsNotProtected() {
    using var profile = new TemporaryDatabase("urd-cookie-classify-missing");
    Assert.False(BrowserSessionSecrets.HasProtectedCookies(Path.GetDirectoryName(profile.Path)!));
  }

  [Theory]
  [InlineData("[]")]
  [InlineData("[{\"name\":\"session\",\"value\":\"v\",\"domain\":\"example.com\",\"path\":\"/\",\"sameSite\":\"Lax\"}]")]
  public void ValidLegacyCookiesAreNotProtected(string contents) {
    using var profile = new TemporaryDatabase("urd-cookie-classify-legacy");
    string root = Path.GetDirectoryName(profile.Path)!;
    File.WriteAllText(SessionCookieFile.PathFor(root), contents);
    Assert.False(BrowserSessionSecrets.HasProtectedCookies(root));
  }

  [Theory]
  [InlineData("urd-secret-v1:AQ==")]
  [InlineData("urd-secret-v1:AAECAw==")]
  public void ProtectedEnvelopeIsRecognizedWithoutDecrypting(string contents) {
    using var profile = new TemporaryDatabase("urd-cookie-classify-protected");
    string root = Path.GetDirectoryName(profile.Path)!;
    File.WriteAllText(SessionCookieFile.PathFor(root), contents);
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
    using var profile = new TemporaryDatabase("urd-cookie-classify-invalid");
    string root = Path.GetDirectoryName(profile.Path)!;
    File.WriteAllText(SessionCookieFile.PathFor(root), contents);
    var error = Assert.Throws<ProfileSecretException>(() => BrowserSessionSecrets.HasProtectedCookies(root));
    Assert.Equal(ProfileSecretFailure.InvalidData, error.Failure);
  }

  [Fact]
  public void MigrationIsRetryableButPlaintextIsRejectedAfterCutover() {
    using var profile = new TemporaryDatabase("urd-cookie-cutover");
    string root = Path.GetDirectoryName(profile.Path)!;
    string path = SessionCookieFile.PathFor(root);
    const string legacy = "[{\"name\":\"session\",\"value\":\"synthetic-secret\",\"domain\":\"example.com\",\"path\":\"/\",\"sameSite\":\"Lax\"}]";
    File.WriteAllText(path, legacy);
    Assert.Throws<ProfileSecretException>(() =>
        BrowserSessionSecrets.ProtectCookies(root, UnavailableProfileSecretProtector.Instance, allowLegacy: true));
    Assert.Equal(legacy, File.ReadAllText(path));

    BrowserSessionSecrets.ProtectCookies(root, TestProfileSecrets.Protector, allowLegacy: true);
    string encrypted = File.ReadAllText(path);
    Assert.DoesNotContain("synthetic-secret", encrypted);
    BrowserSessionSecrets.ProtectCookies(root, TestProfileSecrets.Protector, allowLegacy: true);
    string retried = File.ReadAllText(path);
    Assert.NotEqual(encrypted, retried);
    BrowserSessionSecrets.ProtectCookies(root, TestProfileSecrets.Protector, allowLegacy: false);
    Assert.Equal(retried, File.ReadAllText(path));

    File.WriteAllText(path, "[]");
    Assert.Throws<ProfileSecretException>(() =>
        BrowserSessionSecrets.ProtectCookies(root, TestProfileSecrets.Protector, allowLegacy: false));
    Assert.Equal("[]", File.ReadAllText(path));
  }

  [Fact]
  public void ProtectedSidecarCanBeRetriedAfterCutoverMarkerWasNotCommitted() {
    using var profile = new TemporaryDatabase("urd-cookie-cutover-restart");
    string root = Path.GetDirectoryName(profile.Path)!;
    string path = SessionCookieFile.PathFor(root);
    const string legacy = "[{\"name\":\"session\",\"value\":\"synthetic-secret\",\"domain\":\"example.com\",\"path\":\"/\",\"sameSite\":\"Lax\"}]";
    var profileId = new Guid("c265b871-80c2-4f45-8c88-491a82c8374b");
    byte[] key = Enumerable.Range(0, 32).Select(value => (byte)value).ToArray();
    File.WriteAllText(path, legacy);

    // The sidecar replacement succeeded, but imagine startup stopped before persisting
    // the cutover marker. A later startup must accept the authenticated file idempotently.
    using (var firstStartupProtector = new ProfileSecretProtector(profileId, key))
      BrowserSessionSecrets.ProtectCookies(root, firstStartupProtector, allowLegacy: true);
    string protectedSidecar = File.ReadAllText(path);
    Assert.StartsWith("urd-secret-v1:", protectedSidecar);
    Assert.DoesNotContain("synthetic-secret", protectedSidecar);

    using var retryProtector = new ProfileSecretProtector(profileId, key);
    BrowserSessionSecrets.ProtectCookies(root, retryProtector, allowLegacy: true);

    Assert.NotEqual(protectedSidecar, File.ReadAllText(path));
    Assert.Equal("synthetic-secret", Assert.Single(SessionCookieFile.Read(path, retryProtector).Cookies!).Value);
    Assert.True(BrowserSessionSecrets.HasProtectedCookies(root));
  }

  [Fact]
  public void UnreadableSidecarIsUnavailable() {
    using var profile = new TemporaryDatabase("urd-cookie-classify-unreadable");
    string root = Path.GetDirectoryName(profile.Path)!;
    Directory.CreateDirectory(SessionCookieFile.PathFor(root));
    var error = Assert.Throws<ProfileSecretException>(() => BrowserSessionSecrets.HasProtectedCookies(root));
    Assert.Equal(ProfileSecretFailure.Unavailable, error.Failure);
  }
}
