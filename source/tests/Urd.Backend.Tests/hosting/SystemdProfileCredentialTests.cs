using Urd.Core.Security;
using Urd.Server;
using Xunit;

namespace Urd.Backend.Tests.Hosting;

public sealed class SystemdProfileCredentialTests {
  [Fact]
  public void DerivationUsesStableVersionedContextAndClearsTheMasterBuffer() {
    byte[] master = Enumerable.Range(0, 32).Select(value => (byte)value).ToArray();
    var credential = new SystemdProfileCredential(true, "test.service", () => master);
    var profile = Guid.Parse("01234567-89ab-cdef-0123-456789abcdef");
    const string slot = "f1010101121213131414151515151515";

    byte[] key = credential.DeriveKey(profile, slot);
    Assert.Equal("5B443A5355BB7781DF443853912663A3E4EFC2F7AB3ECD495FCEA6617B39EC60", Convert.ToHexString(key));
    Assert.Equal(new byte[32], master);
  }

  [Theory]
  [InlineData(null, false)]
  [InlineData("1", true)]
  [InlineData("0", true)]
  [InlineData("true", true)]
  [InlineData(" 1", true)]
  public void EnrollmentValueMustBeExactlyOneOrFailClosed(string? value, bool systemdSelected) {
    var credential = SystemdProfileCredential.ForEnrollmentValue(value, null, () => null);
    Assert.Equal(systemdSelected, credential is not null);
    if (credential is not null) {
      Assert.Equal(systemdSelected, credential.EnrollmentRequested);
      Assert.Null(credential.SetupCommand);
    }

    var inUnit = SystemdProfileCredential.ForEnrollmentValue(value, "urd.service", () => new byte[32])!;
    Assert.Equal(systemdSelected, inUnit.EnrollmentRequested);
    Assert.Equal(systemdSelected, inUnit.SetupCommand is null);
    if (value == "1")
      Assert.Equal(32, inUnit.DeriveKey(Guid.NewGuid(), "f1010101121213131414151515151515").Length);
    else if (value is not null)
      Assert.Equal(ProfileSecretFailure.MissingKey, Assert.Throws<ProfileSecretException>(() => { _ = inUnit.DeriveKey(Guid.NewGuid(), "f1010101121213131414151515151515"); }).Failure);
  }

  [Theory]
  [InlineData("0::/system.slice/urd.service", "urd.service")]
  [InlineData("0::/system.slice/urd.worker-1.service", "urd.worker-1.service")]
  [InlineData("0::/user.slice/user-1000.slice/user@1000.service", null)]
  [InlineData("0::/system.slice/urd.service/child.scope", null)]
  [InlineData("0::/system.slice/urd;restart.service", null)]
  public void OnlyOrdinarySystemServiceNamesCanAppearInTheCommand(string cgroup, string? unit) =>
      Assert.Equal(unit, SystemdProfileCredential.FindSystemUnit([cgroup]));

  [Theory]
  [InlineData("/run/credentials/urd.service", "ro,nosuid,nodev,noexec", true)]
  [InlineData("/run/credentials/urd.service", "rw,nosuid,nodev,noexec", false)]
  [InlineData("/run/credentials/other.service", "ro,nosuid,nodev,noexec", false)]
  public void CredentialDirectoryMustBeTheServicesOwnReadOnlyMount(string directory, string options, bool readOnly) =>
      Assert.Equal(readOnly, SystemdProfileCredential.HasReadOnlyMount(
          [$"41 40 0:12 / {directory} {options} - ramfs ramfs rw"], "/run/credentials/urd.service"));

  [Fact]
  public void AmbiguousOrPlainFilesystemMountDoesNotQualify() {
    const string path = "/run/credentials/urd.service";
    const string readOnly = $"40 39 0:12 / {path} ro - ramfs ramfs rw";
    const string ordinary = $"41 40 0:13 / {path} ro - ext4 /dev/vda rw";
    Assert.False(SystemdProfileCredential.HasReadOnlyMount([ordinary], path));
    Assert.False(SystemdProfileCredential.HasReadOnlyMount([readOnly, ordinary], path));
  }
}
