using System.Security.AccessControl;
using System.Security.Principal;
using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Tools;

// A partial log reported to the caller must outlive the output collector.
public sealed class SpillFileTests {
  [Fact]
  public void BashFailureKeepsPrivateRawBytesAtTheReportedPath() {
    byte[] bytes = new byte[ToolOutputLimits.MaxBytes + 1];
    bytes[0] = 0xff;
    ToolOutput result;
    using (var output = new BashOutput()) {
      output.Append(bytes.AsMemory(0, 1));
      output.Append(bytes.AsMemory(1));
      result = output.Failure(new IOException("pipe failed"), 0, "bash");
    }
    string path = result.Details!.Value.GetProperty("partialOutputPath").GetString()!;
    try {
      Assert.Contains(path, result.Text, StringComparison.Ordinal);
      Assert.Equal(bytes, File.ReadAllBytes(path));
      AssertPrivate(path);
    } finally {
      File.Delete(path);
    }
  }

  [Fact]
  public void WindowsNewSpillIsPrivateBeforeWritingEvenWithPermissiveParentAcl() {
    if (!OperatingSystem.IsWindows())
      return;

    VerifyWindowsSpill();
  }

  [System.Runtime.Versioning.SupportedOSPlatform("windows")]
  private static void VerifyWindowsSpill() {
    string directory = Directory.CreateTempSubdirectory("urd-spill-").FullName;
    try {
      using var identity = WindowsIdentity.GetCurrent();
      SecurityIdentifier user = Assert.IsType<SecurityIdentifier>(identity.User);
      var world = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
      var inheritance = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
      var parentSecurity = new DirectorySecurity();
      parentSecurity.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
      parentSecurity.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, inheritance,
          PropagationFlags.None, AccessControlType.Allow));
      parentSecurity.AddAccessRule(new FileSystemAccessRule(world, FileSystemRights.ReadAndExecute, inheritance,
          PropagationFlags.None, AccessControlType.Allow));
      new DirectoryInfo(directory).SetAccessControl(parentSecurity);

      string inheritedProbe = Path.Combine(directory, "inherited-probe");
      File.WriteAllBytes(inheritedProbe, []);
      var inheritedRules = new FileInfo(inheritedProbe).GetAccessControl(AccessControlSections.Access)
          .GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
          .Cast<FileSystemAccessRule>();
      Assert.Contains(inheritedRules, rule => rule.IsInherited && rule.IdentityReference == world &&
          rule.AccessControlType == AccessControlType.Allow && rule.FileSystemRights.HasFlag(FileSystemRights.ReadData));

      string path = Path.Combine(directory, "spill");
      using var spill = new SpillFile(path);
      Assert.Equal(path, spill.Path);
      AssertPrivate(spill.Path);
      Assert.Equal(0, spill.Stream.Length);
    } finally {
      Directory.Delete(directory, recursive: true);
    }
  }

  [Fact]
  public async Task CancellationDiscardsOnlyTheUnpublishedFile() {
    string path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
    using var cancellation = new CancellationTokenSource();
    await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => {
      using var spill = new SpillFile(path);
      AssertPrivate(path);
      await spill.Stream.WriteAsync("partial"u8.ToArray());
      await spill.Stream.FlushAsync();
      await cancellation.CancelAsync();
      await spill.Stream.WriteAsync("more"u8.ToArray(), cancellation.Token);
    });
    Assert.False(File.Exists(path));
  }

  [Fact]
  public void FailedFinalFlushDiscardsTheFileAndPropagatesTheError() {
    string path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
    using var file = new FailedFlushFile(path);
    file.WriteByte(42);
    Assert.Throws<IOException>(() => SpillFile.Close(file, path, published: true));
    Assert.False(File.Exists(path));
  }

  private sealed class FailedFlushFile(string path) : FileStream(path, FileMode.CreateNew, FileAccess.Write) {
    protected override void Dispose(bool disposing) {
      bool fail = disposing && CanWrite;
      base.Dispose(disposing);
      if (fail)
        throw new IOException("Final flush failed.");
    }
  }

  [Fact]
  public void CollisionLeavesTheOriginalFileIntact() {
    string path = Path.GetTempFileName();
    try {
      File.WriteAllText(path, "original");
      Assert.Throws<IOException>(() => new SpillFile(path));
      Assert.Equal("original", File.ReadAllText(path));
    } finally {
      File.Delete(path);
    }
  }

  private static void AssertPrivate(string path) {
    if (!OperatingSystem.IsWindows()) {
      Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
      return;
    }
    var security = new FileInfo(path).GetAccessControl(AccessControlSections.Access);
    Assert.True(security.AreAccessRulesProtected);
    var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier));
    var rule = Assert.Single(rules.Cast<FileSystemAccessRule>());
    using var identity = WindowsIdentity.GetCurrent();
    Assert.Equal(identity.User, rule.IdentityReference);
    Assert.Equal(AccessControlType.Allow, rule.AccessControlType);
    Assert.True(rule.FileSystemRights.HasFlag(FileSystemRights.FullControl));
  }
}
