using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Urd.Backend.Tests.Support;
using Urd.Core.Security;
using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Tools;

public sealed class SessionCookieFileTests {
  private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;

  [Fact]
  public void ProtectedCookiesRoundTripWithoutPlaintextOnDisk() {
    using var profile = new TemporaryDatabase("urd-cookie-protected");
    string path = Path.Combine(Path.GetDirectoryName(profile.Path)!, "profile.cookies.json");
    SessionCookie[] cookies = [new("session", "synthetic-secret", "example.com", "/", -1, true, true, "Lax", null)];

    SessionCookieFile.WriteProtected(path, cookies, TestProfileSecrets.Protector);

    string stored = File.ReadAllText(path);
    Assert.StartsWith(SessionCookieFile.Prefix, stored);
    Assert.DoesNotContain("synthetic-secret", stored);
    var (restored, legacy, _) = SessionCookieFile.Read(path, TestProfileSecrets.Protector);
    Assert.False(legacy);
    Assert.Equal(cookies, restored);
  }

  [Fact]
  public void CookieJarLargerThanOneMiBRoundTripsAndOversizedInputFailsClosed() {
    using var profile = new TemporaryDatabase("urd-cookie-size");
    string path = SessionCookieFile.PathFor(Path.GetDirectoryName(profile.Path)!);
    SessionCookie[] cookies = Enumerable.Range(0, 2500).Select(index =>
        new SessionCookie($"session-{index}", new string('x', 512), "example.com", "/", -1, true, true, "Lax", null)).ToArray();
    SessionCookieFile.WriteProtected(path, cookies, TestProfileSecrets.Protector);
    Assert.True(new FileInfo(path).Length > 1024 * 1024);
    Assert.Equal(cookies, SessionCookieFile.Read(path, TestProfileSecrets.Protector, allowLegacy: false).Cookies);
    using (var file = new FileStream(path, FileMode.Create, FileAccess.Write))
      file.SetLength(SessionCookieFile.MaximumFileBytes + 1L);
    Assert.Throws<ProfileSecretException>(() => SessionCookieFile.Read(path, TestProfileSecrets.Protector));
    Assert.Equal(SessionCookieFile.MaximumFileBytes + 1L, new FileInfo(path).Length);
  }

  [Fact]
  public void ProtectedCookiesCannotBeReadWithUnavailableProtector() {
    using var profile = new TemporaryDatabase("urd-cookie-protected-unavailable");
    string path = Path.Combine(Path.GetDirectoryName(profile.Path)!, "profile.cookies.json");
    SessionCookieFile.WriteProtected(path, [], TestProfileSecrets.Protector);
    string before = File.ReadAllText(path);

    var error = Assert.Throws<ProfileSecretException>(() =>
        SessionCookieFile.Read(path, UnavailableProfileSecretProtector.Instance));
    Assert.Equal(ProfileSecretFailure.Unavailable, error.Failure);
    Assert.Equal(before, File.ReadAllText(path));
  }

  [Fact]
  public void AuthenticationFailurePreservesProtectedFile() {
    using var profile = new TemporaryDatabase("urd-cookie-auth-failure");
    string path = Path.Combine(Path.GetDirectoryName(profile.Path)!, "cookies.json");
    SessionCookieFile.WriteProtected(path, [], TestProfileSecrets.Protector);
    byte[] envelope = Convert.FromBase64String(File.ReadAllText(path)[SessionCookieFile.Prefix.Length..]);
    envelope[^1] ^= 1;
    string corrupt = SessionCookieFile.Prefix + Convert.ToBase64String(envelope);
    File.WriteAllText(path, corrupt);

    var error = Assert.Throws<ProfileSecretException>(() => SessionCookieFile.Read(path, TestProfileSecrets.Protector));
    Assert.Equal(ProfileSecretFailure.InvalidData, error.Failure);
    Assert.Equal(corrupt, File.ReadAllText(path));
  }

  [Fact]
  public void FailedEncryptionPreservesExistingCookies() {
    using var profile = new TemporaryDatabase("urd-cookie-save-failure");
    string path = Path.Combine(Path.GetDirectoryName(profile.Path)!, "cookies.json");
    File.WriteAllText(path, "existing synthetic data");

    Assert.Throws<ProfileSecretException>(() => SessionCookieFile.WriteProtected(path, [], UnavailableProfileSecretProtector.Instance));
    Assert.Equal("existing synthetic data", File.ReadAllText(path));
  }

  [Fact]
  public void StageCreationFailurePreservesOriginal() {
    if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
      return;
    using var profile = new TemporaryDatabase("urd-cookie-stage-failure");
    string path = Path.Combine(Path.GetDirectoryName(profile.Path)!, new string('a', 230));
    File.WriteAllText(path, "original synthetic data");

    var error = Assert.Throws<ProfileSecretException>(() =>
        SessionCookieFile.WriteProtected(path, [], TestProfileSecrets.Protector));
    Assert.Equal(ProfileSecretFailure.Unavailable, error.Failure);
    Assert.Equal("original synthetic data", File.ReadAllText(path));
  }

  [Fact]
  public void EmptyCookiesAreSavedEncrypted() {
    using var profile = new TemporaryDatabase("urd-cookie-signout");
    string path = Path.Combine(Path.GetDirectoryName(profile.Path)!, "cookies.json");
    SessionCookieFile.WriteProtected(path, [], TestProfileSecrets.Protector);

    Assert.StartsWith(SessionCookieFile.Prefix, File.ReadAllText(path));
    var (cookies, legacy, _) = SessionCookieFile.Read(path, TestProfileSecrets.Protector);
    Assert.False(legacy);
    Assert.Empty(cookies!);
  }

  [Theory]
  [InlineData("urd-secret-v1:not-base64!")]
  [InlineData("[]")]
  public async Task CorruptOrPlaintextCookiesAndUnavailableProtectorFailBeforeBrowserSetup(string corrupt) {
    using var profile = new TemporaryDatabase("urd-cookie-launch-failure");
    string root = Path.GetDirectoryName(profile.Path)!;
    string path = SessionCookieFile.PathFor(root);
    await File.WriteAllTextAsync(path, corrupt);

    await Assert.ThrowsAsync<ProfileSecretException>(() => PersistentContext.StartAsync(
        Path.Combine(root, "profile"), path, Path.Combine(root, "cache"), CancellationToken.None, TestProfileSecrets.Protector));
    await Assert.ThrowsAsync<ProfileSecretException>(() => PersistentContext.StartAsync(
        Path.Combine(root, "profile"), path, Path.Combine(root, "cache"), CancellationToken.None));
    Assert.Equal(corrupt, await File.ReadAllTextAsync(path));
    Assert.False(Directory.Exists(Path.Combine(root, "profile")));
    Assert.False(Directory.Exists(Path.Combine(root, "cache")));
  }

  [Fact]
  public async Task ReadRestrictsExistingSidecarAndRemovesLegacyStage() {
    using var profile = new TemporaryDatabase("urd-cookie-file-read");
    string path = Path.Combine(Path.GetDirectoryName(profile.Path)!, "profile.cookies.json");
    await File.WriteAllTextAsync(path, "[{\"name\":\"session\"}]");
    await File.WriteAllTextAsync(path + ".staging", "old session");
    if (OperatingSystem.IsWindows())
      AddEveryoneRead(path);
    else
      File.SetUnixFileMode(path, OwnerOnly | UnixFileMode.GroupRead | UnixFileMode.OtherRead);

    using (var reader = new StreamReader(SessionCookieFile.OpenRead(path)))
      Assert.Equal("[{\"name\":\"session\"}]", await reader.ReadToEndAsync());
    Assert.False(File.Exists(path + ".staging"));
    if (OperatingSystem.IsWindows())
      AssertCurrentUserOnly(path);
    else
      Assert.Equal(OwnerOnly, File.GetUnixFileMode(path));
  }

  [Fact]
  public async Task WriteReplacesSidecarWithEmptySignedOutState() {
    using var profile = new TemporaryDatabase("urd-cookie-file-write");
    string directory = Path.GetDirectoryName(profile.Path)!;
    string path = Path.Combine(directory, "profile.cookies.json");
    await File.WriteAllTextAsync(path, "[{\"name\":\"session\"}]");
    await File.WriteAllTextAsync(path + ".staging", "old session");
    if (OperatingSystem.IsWindows())
      AddEveryoneRead(path);
    else
      File.SetUnixFileMode(path, OwnerOnly | UnixFileMode.GroupRead | UnixFileMode.OtherRead);

    SessionCookieFile.Write(path, "[]");

    Assert.Equal("[]", await File.ReadAllTextAsync(path));
    Assert.Equal(new[] { path }, Directory.GetFiles(directory));
    if (OperatingSystem.IsWindows())
      AssertCurrentUserOnly(path);
    else
      Assert.Equal(OwnerOnly, File.GetUnixFileMode(path));
  }

  [Fact]
  public void WriteCreatesOwnerOnlySidecar() {
    using var profile = new TemporaryDatabase("urd-cookie-file-create");
    string path = Path.Combine(Path.GetDirectoryName(profile.Path)!, "profile.cookies.json");

    SessionCookieFile.Write(path, "[]");

    Assert.Equal("[]", File.ReadAllText(path));
    if (OperatingSystem.IsWindows())
      AssertCurrentUserOnly(path);
    else
      Assert.Equal(OwnerOnly, File.GetUnixFileMode(path));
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
    using var profile = new TemporaryDatabase("urd-cookie-file-missing");
    string path = Path.Combine(Path.GetDirectoryName(profile.Path)!, "profile.cookies.json");
    File.WriteAllText(path + ".staging", "old session");

    Assert.Throws<FileNotFoundException>(() => SessionCookieFile.OpenRead(path));
    Assert.False(File.Exists(path + ".staging"));
  }
}
