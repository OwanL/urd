using System.Net.Sockets;
using System.Runtime.InteropServices;
using Urd.Backend.Tests.Support;
using Urd.Server;
using Xunit;

namespace Urd.Backend.Tests.Hosting;

public sealed class ProfileDiscoveryTests {
  [Fact]
  public async Task OnlyTheLiveProfileLeaseOwnerIsDiscoverable() {
    if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
      return;
    using var profile = new TemporaryDatabase("urd-discovery");
    string root = Path.GetDirectoryName(profile.Path)!;
    string path = Path.Combine(root, "urd.lock");
    Assert.Null(await ProfileDiscovery.FindAsync(root));
    Assert.False(File.Exists(path));
    using var lease = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
    using var stopping = new CancellationTokenSource();
    await using (var listener = ProfileDiscovery.Listen(root, lease, 12345, stopping.Token)) {
      Assert.NotNull(listener);
      await using var occupied = ProfileDiscovery.Listen(root, lease, 12346, stopping.Token);
      Assert.Null(occupied);
      using var silent = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
      await silent.ConnectAsync(LinuxProfileLease.Endpoint(root));
      Assert.Equal(new Uri("http://127.0.0.1:12345"), await ProfileDiscovery.FindAsync(root));
      File.Move(path, path + ".old");
      using var replacement = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
      Assert.Null(await ProfileDiscovery.FindAsync(root));
      await stopping.CancelAsync();
    }
    Assert.Null(await ProfileDiscovery.FindAsync(root));
  }
}
