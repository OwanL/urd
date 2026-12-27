using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Tools;

public sealed class AtomicFileSaveTests : IDisposable {
  private readonly string directory = Directory.CreateTempSubdirectory("urd-atomic-save-").FullName;

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task CancellationAfterStagingDoesNotPublish(bool existing) {
    string path = Path.Combine(directory, "target.txt");
    if (existing)
      await File.WriteAllTextAsync(path, "before");
    using var heldReader = existing && OperatingSystem.IsWindows()
      ? File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete) : null;
    using var cancellation = new CancellationTokenSource();
    var interrupted = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
        AtomicFileSave.SaveAsync(path, create: true, async (original, staged, token) => {
          await staged.WriteAsync("after"u8.ToArray(), token);
          await staged.FlushAsync(token);
          if (heldReader is not null) {
            using var snapshot = new StreamReader(original!, leaveOpen: true);
            Assert.Equal("before", await snapshot.ReadToEndAsync(token));
            var bytes = new byte[6];
            Assert.Equal(bytes.Length, await RandomAccess.ReadAsync(heldReader, bytes, 0, token));
            Assert.Equal("before"u8.ToArray(), bytes);
          } else if (existing) {
            using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            Assert.Equal("before", await reader.ReadToEndAsync(token));
          } else {
            Assert.False(File.Exists(path));
          }
          await cancellation.CancelAsync();
        }, cancellation.Token));
    Assert.Equal(cancellation.Token, interrupted.CancellationToken);
    if (existing)
      Assert.Equal("before", await File.ReadAllTextAsync(path));
    Assert.Equal(existing ? [path] : [], Directory.GetFileSystemEntries(directory));
  }

  [Fact]
  public async Task CreationDoesNotClobberAnOutsideWriter() {
    string path = Path.Combine(directory, "target.txt");
    bool nameReserved = false;
    Exception? failure = await Record.ExceptionAsync(() => AtomicFileSave.SaveAsync(path, create: true, async (_, stage, token) => {
      await stage.WriteAsync("staged"u8.ToArray(), token);
      try {
        await File.WriteAllTextAsync(path, "outside", token);
      } catch (IOException error) when (OperatingSystem.IsWindows() && (error.HResult & 0xffff) is 32 or 6800) {
        // TxF may reserve the name until commit, instead of letting the outside writer win.
        nameReserved = true;
      }
    }, CancellationToken.None));
    if (nameReserved)
      Assert.Null(failure);
    else
      Assert.IsType<IOException>(failure);
    Assert.Equal(nameReserved ? "staged" : "outside", await File.ReadAllTextAsync(path));
    Assert.Equal([path], Directory.GetFileSystemEntries(directory));
  }

  [Fact]
  public async Task UnixReplacementRefusesASymlinkSwappedInDuringPreparation() {
    if (OperatingSystem.IsWindows())
      return;
    string path = Path.Combine(directory, "target.txt");
    string moved = Path.Combine(directory, "moved.txt");
    await File.WriteAllTextAsync(path, "before");
    await Assert.ThrowsAsync<IOException>(() => AtomicFileSave.SaveAsync(path, create: false, async (_, stage, token) => {
      await stage.WriteAsync("after"u8.ToArray(), token);
      File.Move(path, moved);
      File.CreateSymbolicLink(path, moved);
    }, CancellationToken.None));
    Assert.Equal(moved, new FileInfo(path).LinkTarget);
    Assert.Equal("before", await File.ReadAllTextAsync(moved));
    Assert.Equal(2, Directory.GetFileSystemEntries(directory).Length);
  }

  [Fact]
  public async Task SaveWillNotBreakAHardLink() {
    string path = Path.Combine(directory, "target.txt");
    string alias = Path.Combine(directory, "alias.txt");
    await File.WriteAllTextAsync(path, "before");
    if (OperatingSystem.IsWindows())
      Assert.True(CreateHardLink(alias, path, IntPtr.Zero));
    else
      Assert.Equal(0, link(path, alias));

    var write = await Write(path);
    Assert.True(write.IsError, write.Text);
    Assert.Equal("before", await File.ReadAllTextAsync(path));
    await File.WriteAllTextAsync(alias, "shared");
    Assert.Equal("shared", await File.ReadAllTextAsync(path));
    Assert.Equal(2, Directory.GetFileSystemEntries(directory).Length);
  }

  [Fact]
  public async Task WindowsSaveDoesNotDiscardNamedStreams() {
    if (!OperatingSystem.IsWindows())
      return;
    string path = Path.Combine(directory, "target.txt");
    await File.WriteAllTextAsync(path, "before");
    await File.WriteAllTextAsync(path + ":meta", "metadata");

    var write = await Write(path);
    Assert.False(write.IsError, write.Text);
    Assert.Equal("after", await File.ReadAllTextAsync(path));
    Assert.Equal("metadata", await File.ReadAllTextAsync(path + ":meta"));
    Assert.True((await Write(path + ":meta")).IsError);
    Assert.Equal("metadata", await File.ReadAllTextAsync(path + ":meta"));
    Assert.Equal([path], Directory.GetFileSystemEntries(directory));
  }

  [Theory]
  [InlineData("")]
  [InlineData("original content longer than the replacement")]
  public async Task WindowsSavePreservesFileIdentityAndCreationTime(string original) {
    if (!OperatingSystem.IsWindows())
      return;
    string path = Path.Combine(directory, "target.txt");
    await File.WriteAllTextAsync(path, original);
    var created = new DateTime(2019, 1, 2, 3, 4, 5, DateTimeKind.Utc);
    File.SetCreationTimeUtc(path, created);
    using var reader = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
    var identity = ReadIdentity(reader);

    var write = await Write(path);
    Assert.False(write.IsError, write.Text);
    Assert.Equal("after", await File.ReadAllTextAsync(path));
    using var saved = File.OpenHandle(path, FileMode.Open, FileAccess.Read);
    Assert.Equal(identity, ReadIdentity(saved));
    Assert.Equal(created, File.GetCreationTimeUtc(path));
  }

  [Fact]
  public async Task WindowsSaveDoesNotReplaceAProtectedAclWithInheritedAccess() {
    if (!OperatingSystem.IsWindows())
      return;
    string path = Path.Combine(directory, "protected.txt");
    await File.WriteAllTextAsync(path, "before");
    var file = new FileInfo(path);
    FileSecurity access = file.GetAccessControl(AccessControlSections.Access);
    access.SetAccessRuleProtection(isProtected: true, preserveInheritance: true);
    file.SetAccessControl(access);
    const AccessControlSections sections = AccessControlSections.Owner | AccessControlSections.Group | AccessControlSections.Access;
    byte[] security = file.GetAccessControl(sections).GetSecurityDescriptorBinaryForm();
    File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.Hidden);

    var write = await Write(path);
    Assert.False(write.IsError, write.Text);
    Assert.Equal("after", await File.ReadAllTextAsync(path));
    Assert.Equal(security, file.GetAccessControl(sections).GetSecurityDescriptorBinaryForm());
    Assert.True(File.GetAttributes(path).HasFlag(FileAttributes.Hidden));
    Assert.Equal([path], Directory.GetFileSystemEntries(directory));
  }

  [Fact]
  public async Task WindowsSaveRespectsWriteProtection() {
    if (!OperatingSystem.IsWindows())
      return;
    string path = Path.Combine(directory, "target.txt");
    await File.WriteAllTextAsync(path, "before");
    FileAttributes attributes = File.GetAttributes(path);
    File.SetAttributes(path, attributes | FileAttributes.ReadOnly);
    try {
      var write = await Write(path);
      Assert.True(write.IsError, write.Text);
      Assert.Equal("before", await File.ReadAllTextAsync(path));
      Assert.True(File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly));
    } finally {
      File.SetAttributes(path, attributes);
    }
  }

  [Theory]
  [InlineData(1)]
  [InlineData(1024)]
  public async Task LinuxSaveRefusesFilesWithExtendedAttributes(int size) {
    if (!OperatingSystem.IsLinux())
      return;
    string path = Path.Combine(directory, "target.txt");
    await File.WriteAllTextAsync(path, "before");
    const string name = "user.urd-test";
    byte[] value = Enumerable.Repeat((byte)42, size).ToArray();
    Assert.Equal(0, setxattr(path, name, value, (nuint)size, 0));

    var write = await Write(path);
    Assert.True(write.IsError, write.Text);
    Assert.Equal("before", await File.ReadAllTextAsync(path));
    var preserved = new byte[size];
    Assert.Equal((nint)size, getxattr(path, name, preserved, (nuint)size));
    Assert.Equal(value, preserved);
    Assert.Equal([path], Directory.GetFileSystemEntries(directory));
  }

  [Fact]
  public async Task UnixSavePreservesExecutableAndRestrictiveMode() {
    if (OperatingSystem.IsWindows())
      return;
    string path = Path.Combine(directory, "target.txt");
    await File.WriteAllTextAsync(path, "before");
    const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    File.SetUnixFileMode(path, mode);
    using var reader = File.OpenRead(path);

    var write = await Write(path);
    Assert.False(write.IsError, write.Text);
    Assert.Equal("after", await File.ReadAllTextAsync(path));
    Assert.Equal(mode, File.GetUnixFileMode(path));
    using var original = new StreamReader(reader);
    Assert.Equal("before", await original.ReadToEndAsync());
    Assert.Equal([path], Directory.GetFileSystemEntries(directory));
  }

  [Theory]
  [InlineData("com.apple.quarantine", true)]
  [InlineData("user.urd-test", false)]
  public async Task MacSavePreservesQuarantineAndRefusesUnknownAttributes(string name, bool supported) {
    if (!OperatingSystem.IsMacOS())
      return;
    string path = Path.Combine(directory, "target.txt");
    await File.WriteAllTextAsync(path, "before");
    byte[] value = "0081;65a12345;Urd;"u8.ToArray();
    Assert.Equal(0, SetMacAttribute(path, name, value, (nuint)value.Length, 0, 0));

    var write = await Write(path);
    Assert.Equal(!supported, write.IsError);
    Assert.Equal(supported ? "after" : "before", await File.ReadAllTextAsync(path));
    var preserved = new byte[value.Length];
    Assert.Equal((nint)value.Length, GetMacAttribute(path, name, preserved, (nuint)value.Length, 0, 0));
    Assert.Equal(value, preserved);
    Assert.Equal([path], Directory.GetFileSystemEntries(directory));
  }

  [Theory]
  [InlineData("/bin/chmod", "+a", "everyone allow read")]
  [InlineData("/usr/bin/chflags", "nodump", null)]
  public async Task MacSaveRefusesAclOrFlags(string command, string option, string? argument) {
    if (!OperatingSystem.IsMacOS())
      return;
    string path = Path.Combine(directory, "target.txt");
    await File.WriteAllTextAsync(path, "before");
    var start = new System.Diagnostics.ProcessStartInfo(command) { ArgumentList = { option } };
    if (argument is not null)
      start.ArgumentList.Add(argument);
    start.ArgumentList.Add(path);
    using var process = System.Diagnostics.Process.Start(start)!;
    await process.WaitForExitAsync();
    Assert.Equal(0, process.ExitCode);
    Assert.True((await Write(path)).IsError);
    Assert.Equal("before", await File.ReadAllTextAsync(path));
    Assert.Equal([path], Directory.GetFileSystemEntries(directory));
  }

  [DllImport("libc", EntryPoint = "setxattr", BestFitMapping = false, ThrowOnUnmappableChar = true)]
  private static extern int SetMacAttribute([MarshalAs(UnmanagedType.LPUTF8Str)] string path,
      [MarshalAs(UnmanagedType.LPUTF8Str)] string name, byte[] value, nuint size, uint position, int options);

  [DllImport("libc", EntryPoint = "getxattr", BestFitMapping = false, ThrowOnUnmappableChar = true)]
  private static extern nint GetMacAttribute([MarshalAs(UnmanagedType.LPUTF8Str)] string path,
      [MarshalAs(UnmanagedType.LPUTF8Str)] string name, [Out] byte[] value, nuint size, uint position, int options);

  private Task<ToolOutput> Write(string path) => new WriteTool(new FileMutationQueue()).RunAsync(
      JsonSerializer.SerializeToElement(new { path, content = "after" }),
      new ToolContext(directory, Guid.NewGuid(), "atomic-save", false, _ => { }), CancellationToken.None);

  private static (ulong Volume, Guid FileId) ReadIdentity(SafeFileHandle file) {
    const int fileIdInfo = 18;
    Assert.True(GetFileInformationByHandleEx(file, fileIdInfo, out FileIdentity identity, (uint)Marshal.SizeOf<FileIdentity>()));
    Assert.NotEqual(Guid.Empty, identity.FileId);
    return (identity.Volume, identity.FileId);
  }

  [StructLayout(LayoutKind.Sequential)]
  private struct FileIdentity {
    internal ulong Volume;
    internal Guid FileId;
  }

  [DllImport("kernel32.dll", SetLastError = true)]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass, out FileIdentity info, uint size);

  [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool CreateHardLink(string alias, string existing, IntPtr reserved);

  [DllImport("libc", SetLastError = true, BestFitMapping = false, ThrowOnUnmappableChar = true)]
  private static extern int link([MarshalAs(UnmanagedType.LPUTF8Str)] string existing,
      [MarshalAs(UnmanagedType.LPUTF8Str)] string alias);

  [DllImport("libc", BestFitMapping = false, ThrowOnUnmappableChar = true)]
  private static extern int setxattr([MarshalAs(UnmanagedType.LPUTF8Str)] string path,
      [MarshalAs(UnmanagedType.LPUTF8Str)] string name, byte[] value, nuint size, int flags);

  [DllImport("libc", BestFitMapping = false, ThrowOnUnmappableChar = true)]
  private static extern nint getxattr([MarshalAs(UnmanagedType.LPUTF8Str)] string path,
      [MarshalAs(UnmanagedType.LPUTF8Str)] string name, [Out] byte[] value, nuint size);

  public void Dispose() => Directory.Delete(directory, recursive: true);
}
