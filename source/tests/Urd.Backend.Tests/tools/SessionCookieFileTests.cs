using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Urd.Backend.Tests.Support;
using Urd.Core.Security;
using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Tools;

public sealed class SessionCookieFileTests : IDisposable {
  private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;
  private readonly string root = Directory.CreateTempSubdirectory("urd-cookie-").FullName;
  private string Sidecar => SessionCookieFile.PathFor(root);

  public void Dispose() => Directory.Delete(root, recursive: true);

  [Fact]
  public void ProtectedCookiesRoundTripWithoutPlaintextOnDisk() {
    SessionCookie[] cookies = [new("session", "synthetic-secret", "example.com", "/", -1, true, true, "Lax", null)];

    SessionCookieFile.WriteProtected(Sidecar, cookies, TestProfileSecrets.Protector);

    string stored = File.ReadAllText(Sidecar);
    Assert.StartsWith(SessionCookieFile.Prefix, stored);
    Assert.DoesNotContain("synthetic-secret", stored);
    var (restored, legacy, _) = SessionCookieFile.Read(Sidecar, TestProfileSecrets.Protector);
    Assert.False(legacy);
    Assert.Equal(cookies, restored);
  }

  [Fact]
  public void CookieJarLargerThanOneMiBRoundTripsAndOversizedInputFailsClosed() {
    SessionCookie[] cookies = Enumerable.Range(0, 2500).Select(index =>
        new SessionCookie($"session-{index}", new string('x', 512), "example.com", "/", -1, true, true, "Lax", null)).ToArray();
    SessionCookieFile.WriteProtected(Sidecar, cookies, TestProfileSecrets.Protector);
    Assert.True(new FileInfo(Sidecar).Length > 1024 * 1024);
    Assert.Equal(cookies, SessionCookieFile.Read(Sidecar, TestProfileSecrets.Protector, allowLegacy: false).Cookies);
    using (var file = new FileStream(Sidecar, FileMode.Create, FileAccess.Write))
      file.SetLength(SessionCookieFile.MaximumFileBytes + 1L);
    Assert.Throws<ProfileSecretException>(() => SessionCookieFile.Read(Sidecar, TestProfileSecrets.Protector));
    Assert.Equal(SessionCookieFile.MaximumFileBytes + 1L, new FileInfo(Sidecar).Length);
  }

  [Fact]
  public void ProtectedCookiesCannotBeReadWithUnavailableProtector() {
    SessionCookieFile.WriteProtected(Sidecar, [], TestProfileSecrets.Protector);
    string before = File.ReadAllText(Sidecar);

    var error = Assert.Throws<ProfileSecretException>(() =>
        SessionCookieFile.Read(Sidecar, UnavailableProfileSecretProtector.Instance));
    Assert.Equal(ProfileSecretFailure.Unavailable, error.Failure);
    Assert.Equal(before, File.ReadAllText(Sidecar));
  }

  [Fact]
  public void AuthenticationFailurePreservesProtectedFile() {
    SessionCookieFile.WriteProtected(Sidecar, [], TestProfileSecrets.Protector);
    byte[] envelope = Convert.FromBase64String(File.ReadAllText(Sidecar)[SessionCookieFile.Prefix.Length..]);
    envelope[^1] ^= 1;
    string corrupt = SessionCookieFile.Prefix + Convert.ToBase64String(envelope);
    File.WriteAllText(Sidecar, corrupt);

    var error = Assert.Throws<ProfileSecretException>(() => SessionCookieFile.Read(Sidecar, TestProfileSecrets.Protector));
    Assert.Equal(ProfileSecretFailure.InvalidData, error.Failure);
    Assert.Equal(corrupt, File.ReadAllText(Sidecar));
  }

  [Fact]
  public void FailedEncryptionPreservesExistingCookies() {
    File.WriteAllText(Sidecar, "existing synthetic data");

    Assert.Throws<ProfileSecretException>(() => SessionCookieFile.WriteProtected(Sidecar, [], UnavailableProfileSecretProtector.Instance));
    Assert.Equal("existing synthetic data", File.ReadAllText(Sidecar));
  }

  [Fact]
  public void StageCreationFailurePreservesOriginal() {
    if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
      return;
    string longPath = Path.Combine(root, new string('a', 230));
    File.WriteAllText(longPath, "original synthetic data");

    var error = Assert.Throws<ProfileSecretException>(() =>
        SessionCookieFile.WriteProtected(longPath, [], TestProfileSecrets.Protector));
    Assert.Equal(ProfileSecretFailure.Unavailable, error.Failure);
    Assert.Equal("original synthetic data", File.ReadAllText(longPath));
  }

  [Fact]
  public void EmptyCookiesAreSavedEncrypted() {
    SessionCookieFile.WriteProtected(Sidecar, [], TestProfileSecrets.Protector);

    Assert.StartsWith(SessionCookieFile.Prefix, File.ReadAllText(Sidecar));
    var (cookies, legacy, _) = SessionCookieFile.Read(Sidecar, TestProfileSecrets.Protector);
    Assert.False(legacy);
    Assert.Empty(cookies!);
  }

  [Theory]
  [InlineData("urd-secret-v1:not-base64!")]
  [InlineData("[]")]
  public async Task CorruptOrPlaintextCookiesAndUnavailableProtectorFailBeforeBrowserSetup(string corrupt) {
    await File.WriteAllTextAsync(Sidecar, corrupt);

    await Assert.ThrowsAsync<ProfileSecretException>(() => PersistentContext.StartAsync(
        Path.Combine(root, "profile"), Sidecar, Path.Combine(root, "cache"), CancellationToken.None, TestProfileSecrets.Protector));
    await Assert.ThrowsAsync<ProfileSecretException>(() => PersistentContext.StartAsync(
        Path.Combine(root, "profile"), Sidecar, Path.Combine(root, "cache"), CancellationToken.None));
    Assert.Equal(corrupt, await File.ReadAllTextAsync(Sidecar));
    Assert.False(Directory.Exists(Path.Combine(root, "profile")));
    Assert.False(Directory.Exists(Path.Combine(root, "cache")));
  }

  [Fact]
  public async Task ReadRestrictsExistingSidecarAndRemovesLegacyStage() {
    await WriteSharedSidecarAsync();

    using (var reader = new StreamReader(SessionCookieFile.OpenRead(Sidecar)))
      Assert.Equal("[{\"name\":\"session\"}]", await reader.ReadToEndAsync());
    Assert.False(File.Exists(Sidecar + ".staging"));
    AssertOwnerOnly();
  }

  [Fact]
  public async Task WriteReplacesSidecarWithEmptySignedOutState() {
    await WriteSharedSidecarAsync();

    SessionCookieFile.Write(Sidecar, "[]");

    Assert.Equal("[]", await File.ReadAllTextAsync(Sidecar));
    Assert.Equal(new[] { Sidecar }, Directory.GetFiles(root));
    AssertOwnerOnly();
  }

  [Fact]
  public void WriteCreatesOwnerOnlySidecar() {
    SessionCookieFile.Write(Sidecar, "[]");

    Assert.Equal("[]", File.ReadAllText(Sidecar));
    AssertOwnerOnly();
  }

  private async Task WriteSharedSidecarAsync() {
    await File.WriteAllTextAsync(Sidecar, "[{\"name\":\"session\"}]");
    await File.WriteAllTextAsync(Sidecar + ".staging", "old session");
    if (OperatingSystem.IsWindows())
      AddEveryoneRead(Sidecar);
    else
      File.SetUnixFileMode(Sidecar, OwnerOnly | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
  }

  private void AssertOwnerOnly() {
    if (OperatingSystem.IsWindows())
      AssertCurrentUserOnly(Sidecar);
    else
      Assert.Equal(OwnerOnly, File.GetUnixFileMode(Sidecar));
  }

  [SupportedOSPlatform("windows")]
  private static void AddEveryoneRead(string path) {
    var file = new FileInfo(path);
    var security = file.GetAccessControl(AccessControlSections.Access);
    security.AddAccessRule(new FileSystemAccessRule(
        new SecurityIdentifier(WellKnownSidType.WorldSid, null), FileSystemRights.Read, AccessControlType.Allow));
    file.SetAccessControl(security);
  }

  [SupportedOSPlatform("windows")]
  private static void AssertCurrentUserOnly(string path) {
    var security = new FileInfo(path).GetAccessControl(AccessControlSections.Access);
    Assert.True(security.AreAccessRulesProtected);
    var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
    var rule = Assert.IsType<FileSystemAccessRule>(Assert.Single(rules.Cast<FileSystemAccessRule>()));
    using var identity = WindowsIdentity.GetCurrent();
    Assert.Equal(identity.User, rule.IdentityReference);
    Assert.Equal(AccessControlType.Allow, rule.AccessControlType);
    Assert.True(rule.FileSystemRights.HasFlag(FileSystemRights.FullControl));
  }

  [Fact]
  public void MissingSidecarStillRemovesLegacyStage() {
    File.WriteAllText(Sidecar + ".staging", "old session");

    Assert.Throws<FileNotFoundException>(() => SessionCookieFile.OpenRead(Sidecar));
    Assert.False(File.Exists(Sidecar + ".staging"));
  }
}
