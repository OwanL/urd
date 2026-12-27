using Urd.Backend.Tests.Support;
using Urd.Server;
using Xunit;

namespace Urd.Backend.Tests.Hosting;

public sealed class ProfileDiscoveryTests {
  [Fact]
  public async Task AnUnknownProtocolNeverReceivesTheCommand() {
    if (!ProfileDiscovery.Supported)
      return;
    using var profile = new TemporaryDatabase("urd-version");
    string root = Path.GetDirectoryName(profile.Path)!;
    TestProfileOwner.PrepareForDiscovery(root);
    using var lease = ProfileLease.Acquire(Path.Combine(root, "urd.lock"));
    using var listener = new ProfileChannel(root);
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    var query = ProfileDiscovery.QueryAsync(root, ["settings"]);
    using var stream = await listener.AcceptAsync(timeout.Token);
    byte[] header = [ProfileDiscovery.Version + 1, 1, 0, 0, 0, 0, 0];
#pragma warning disable S3869 // The test owns the lease through disconnect.
    System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(3), lease.SafeFileHandle.DangerousGetHandle().ToInt32());
#pragma warning restore S3869
    await stream.WriteAsync(header, timeout.Token);
    Assert.Null(await query);
    Assert.Equal(0, await stream.ReadAsync(new byte[1], timeout.Token));
  }

  [Fact]
  public async Task AClientHasTimeToVerifyTheGreetingBeforeSendingItsCommand() {
    if (!ProfileDiscovery.Supported)
      return;
    using var profile = new TemporaryDatabase("urd-handshake");
    string root = Path.GetDirectoryName(profile.Path)!;
    TestProfileOwner.PrepareForDiscovery(root);
    using var lease = ProfileLease.Acquire(Path.Combine(root, "urd.lock"));
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    var operations = new ProfileOperations(root, () => Assert.Fail());
    await using var listener = ProfileDiscovery.Listen(root, lease, 12345, operations, timeout.Token);
    using var stream = await ProfileChannel.ConnectAsync(root, timeout.Token);
    await stream.ReadExactlyAsync(new byte[7], timeout.Token);
    // A cold CLI on a busy machine can spend much of its one-second budget verifying the peer.
    await Task.Delay(500, timeout.Token);
    await ProfileDiscovery.WriteAsync(stream, """{"Arguments":["unknown"]}"""u8.ToArray(), timeout.Token);
    var result = await ProfileDiscovery.ReadAsync(stream, ProfileDiscovery.MaximumResponse, timeout.Token);
    using var reply = System.Text.Json.JsonDocument.Parse(result);
    Assert.Equal(2, reply.RootElement.GetProperty("exit").GetInt32());
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task PeerRemainsConnectedWhileTheClientVerifiesTheFinalReply(bool command) {
    if (!ProfileDiscovery.Supported)
      return;
    using var profile = new TemporaryDatabase("urd-reply");
    string root = Path.GetDirectoryName(profile.Path)!;
    TestProfileOwner.PrepareForDiscovery(root);
    using var lease = ProfileLease.Acquire(Path.Combine(root, "urd.lock"));
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    var operations = new ProfileOperations(root, () => Assert.Fail());
    await using var listener = ProfileDiscovery.Listen(root, lease, 12345, operations, timeout.Token);
    using var stream = await ProfileChannel.ConnectAsync(root, timeout.Token);
    byte[] greeting = new byte[7];
    await stream.ReadExactlyAsync(greeting, timeout.Token);
    if (command) {
      await ProfileDiscovery.WriteAsync(stream, """{"Arguments":["unknown"]}"""u8.ToArray(), timeout.Token);
      await ProfileDiscovery.ReadAsync(stream, ProfileDiscovery.MaximumResponse, timeout.Token);
    }

    // A client may be descheduled between reading the last byte and checking the peer PID.
    using var delay = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stream.ReadAsync(new byte[1], delay.Token).AsTask());
    int descriptor = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(greeting.AsSpan(3));
    Assert.True(ProfileChannel.Verify(stream, root, descriptor));
  }

  [Fact]
  public void DarwinLeaseIsVisibleOnlyAsTheCurrentOwnersWholeFileLock() {
    if (!OperatingSystem.IsMacOS() || !ProfileDiscovery.Supported)
      return;
    using var profile = new TemporaryDatabase("urd-ofd");
    string root = Path.GetDirectoryName(profile.Path)!;
    string path = Path.Combine(root, "urd.lock");
    using (var lease = ProfileLease.Acquire(path)) {
      Assert.True(DarwinProfileLease.Owns(root, Environment.ProcessId));
      Assert.False(DarwinProfileLease.Owns(root, Environment.ProcessId + 1));
      Assert.Throws<IOException>(() => new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None));
      Assert.True(DarwinProfileLease.Owns(root, Environment.ProcessId));
    }
    using var legacy = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    Assert.False(DarwinProfileLease.Owns(root, Environment.ProcessId));
    Assert.Throws<IOException>(() => ProfileLease.Acquire(path));
  }

  [Fact]
  public async Task OnlyTheLiveProfileLeaseOwnerIsDiscoverable() {
    if (!ProfileDiscovery.Supported)
      return;
    using var profile = new TemporaryDatabase("urd-discovery");
    string root = Path.GetDirectoryName(profile.Path)!;
    string path = Path.Combine(root, "urd.lock");
    async Task<Uri?> StatusAsync() => (await ProfileDiscovery.QueryAsync(root, ["status"]))?.Origin;
    Assert.Null(await StatusAsync());
    Assert.False(File.Exists(path));
    TestProfileOwner.PrepareForDiscovery(root);
    using var lease = ProfileLease.Acquire(path);
    using var stopping = new CancellationTokenSource();
    var operations = new ProfileOperations(root, () => Assert.Fail());
    await using (var listener = ProfileDiscovery.Listen(root, lease, 12345, operations, stopping.Token)) {
      Assert.NotNull(listener);
      await using var occupied = ProfileDiscovery.Listen(root, lease, 12346, operations, stopping.Token);
      Assert.Null(occupied);
      using var silent = await ProfileChannel.ConnectAsync(root, stopping.Token);
      Assert.Equal(new Uri("http://127.0.0.1:12345"), await StatusAsync());
      if (OperatingSystem.IsWindows()) {
        Assert.Throws<IOException>(() => File.Move(path, path + ".old"));
        await lease.DisposeAsync();
        Assert.Null(await StatusAsync());
        await stopping.CancelAsync();
        return;
      }
      File.Move(path, path + ".old");
      using var replacement = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
      Assert.Null(await StatusAsync());
      await stopping.CancelAsync();
    }
    Assert.Null(await StatusAsync());
  }
}
