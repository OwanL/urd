using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Urd.Backend.Tests.Support;
using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Tools;

public sealed class SessionCookieFileTests {
  private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;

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
