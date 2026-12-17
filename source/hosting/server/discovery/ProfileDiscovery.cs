using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text.Json;
using System.Runtime.InteropServices;

namespace Urd.Server;

// Discovery is optional. The socket name locates a candidate; only the OS can establish ownership.
internal sealed class ProfileDiscovery : IAsyncDisposable {
  internal const byte Version = 2;
  internal const int MaximumRequest = 16 * 1024;
  internal const int MaximumResponse = 64 * 1024;
  private const int ReplyBytes = 7; // version, loopback port, file descriptor hint
  private readonly CancellationTokenSource stop;
  private readonly Task serving;

  private ProfileDiscovery(ProfileChannel listener, FileStream lease, int port, ProfileOperations? operations, CancellationToken stopping) {
    byte[] reply = new byte[ReplyBytes];
    reply[0] = Version;
    BinaryPrimitives.WriteUInt16LittleEndian(reply.AsSpan(1), checked((ushort)port));
#pragma warning disable S3869 // Only a descriptor number hint; Program retains the lease through shutdown.
    BinaryPrimitives.WriteInt32LittleEndian(reply.AsSpan(3), (int)lease.SafeFileHandle.DangerousGetHandle());
#pragma warning restore S3869
    stop = CancellationTokenSource.CreateLinkedTokenSource(stopping);
    serving = ServeAsync(listener, reply, operations, stop.Token);
  }

  internal static bool Supported => OperatingSystem.IsMacOS()
      ? RuntimeInformation.ProcessArchitecture == Architecture.Arm64
      : (OperatingSystem.IsWindows() || OperatingSystem.IsLinux()) && RuntimeInformation.ProcessArchitecture == Architecture.X64;

  internal static ProfileDiscovery? Listen(string root, FileStream lease, int port,
      CancellationToken stopping, ProfileOperations? operations = null) {
    if (!Supported || stopping.IsCancellationRequested)
      return null;
    ProfileChannel? listener = null;
    try {
      if (OperatingSystem.IsMacOS() && !DarwinProfileLease.Owns(root, Environment.ProcessId, hostLease: false))
        return null;
      listener = new ProfileChannel(root);
      return new ProfileDiscovery(listener, lease, port, operations, stopping);
    } catch (Exception error) when (error is SocketException or NotSupportedException or EntryPointNotFoundException or IOException or UnauthorizedAccessException) {
      listener?.Dispose();
      return null;
    }
  }

  private static async Task ServeAsync(ProfileChannel listener, byte[] reply, ProfileOperations? operations, CancellationToken stopping) {
    using (listener) {
      // Bound idle clients without letting a single slow request block status or open.
      await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => RespondAsync()));
    }

    async Task RespondAsync() {
      await Task.Yield();
      try {
        while (!stopping.IsCancellationRequested) {
          using var stream = await listener.AcceptAsync(stopping);
          try {
            if (ProfileChannel.Peer(stream) <= 0)
              continue;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            deadline.CancelAfter(TimeSpan.FromMilliseconds(300));
            await stream.WriteAsync(reply, deadline.Token);
            if (operations is null)
              continue;
            byte[] request = await ReadAsync(stream, MaximumRequest, deadline.Token);
            if (JsonSerializer.Deserialize<string[]>(request) is not { } args)
              continue;
            deadline.Token.ThrowIfCancellationRequested();
            deadline.CancelAfter(TimeSpan.FromSeconds(2));
            if (args is ["host", ..] or ["portable-stop"]) {
              // An accepted action may withdraw discovery before its admission reply.
              using var admission = new CancellationTokenSource(TimeSpan.FromSeconds(2));
              byte[] decision = args is ["portable-stop"] ? await operations.RunAsync(args) : await operations.HostAsync(stream, args);
              await WriteAsync(stream, decision, admission.Token);
              continue;
            }
            byte[] result = args is ["sql", ..]
                ? await operations.Sql.QueryAsync(stream, BinaryPrimitives.ReadInt32LittleEndian(reply.AsSpan(3)), request, stopping)
                : await operations.RunAsync(args);
            if (result.Length <= MaximumResponse)
              await WriteAsync(stream, result, deadline.Token);
          } catch (Exception error) when (error is SocketException or IOException or OperationCanceledException
              or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException
              or Microsoft.Data.Sqlite.SqliteException) {
            // A disconnected client or unavailable catalog doesn't disable discovery for the next caller.
          }
        }
      } catch (OperationCanceledException) when (stopping.IsCancellationRequested) {
        // Listener withdrawn before profile drain.
      } catch (Exception error) when (error is SocketException or IOException or UnauthorizedAccessException) {
        // Loss of discovery must not stop the server.
      }
    }
  }

  internal static async Task<Uri?> FindAsync(string root, CancellationToken cancellation = default) =>
      (await QueryAsync(root, [], cancellation))?.Origin;

  internal static async Task<(Uri Origin, string? Result)?> QueryAsync(string root, string[] args,
      CancellationToken cancellation = default) => await QueryAsync(root, args, null, cancellation);

  internal static async Task<(Uri Origin, string? Result)?> QueryAsync(string root, string[] args,
      int? expectedChild, CancellationToken cancellation, Action? sent = null) {
    if (!Supported)
      return null;
    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
    deadline.CancelAfter(TimeSpan.FromSeconds(1));
    try {
      using var stream = await ProfileChannel.ConnectAsync(root, null, deadline.Token);
      byte[] reply = new byte[ReplyBytes];
      await stream.ReadExactlyAsync(reply, deadline.Token);
      int port = BinaryPrimitives.ReadUInt16LittleEndian(reply.AsSpan(1));
      int fd = BinaryPrimitives.ReadInt32LittleEndian(reply.AsSpan(3));
      if (expectedChild is not null && ProfileChannel.Peer(stream) != expectedChild)
        return null;
      if (reply[0] != Version || port == 0 || fd < 0 || !ProfileChannel.Verify(stream, root, fd) || deadline.IsCancellationRequested)
        return null;
      var origin = new Uri($"http://127.0.0.1:{port}");
      if (args is [] or ["status" or "open"])
        return (origin, null);

      deadline.CancelAfter(TimeSpan.FromSeconds(2));
      byte[] request = JsonSerializer.SerializeToUtf8Bytes(args);
      if (request.Length > MaximumRequest)
        return null;
      await WriteAsync(stream, request, deadline.Token);
      sent?.Invoke();
      byte[] result = await ReadAsync(stream, MaximumResponse, deadline.Token);
      using var document = JsonDocument.Parse(result);
      if ((args is not (["host", ..] or ["portable-stop"]) && !ProfileChannel.Verify(stream, root, fd)) || deadline.IsCancellationRequested)
        return null;
      return (origin, JsonSerializer.Serialize(document.RootElement));
    } catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) {
      return null;
    } catch (Exception error) when (error is SocketException or NotSupportedException or EntryPointNotFoundException or IOException or UnauthorizedAccessException or JsonException) {
      return null;
    }
  }

  internal static async Task WriteAsync(Stream stream, byte[] payload, CancellationToken cancellation) {
    byte[] length = new byte[sizeof(int)];
    BinaryPrimitives.WriteInt32LittleEndian(length, payload.Length);
    await stream.WriteAsync(length, cancellation);
    await stream.WriteAsync(payload, cancellation);
  }

  internal static async Task<byte[]> ReadAsync(Stream stream, int limit, CancellationToken cancellation) {
    byte[] length = new byte[sizeof(int)];
    await stream.ReadExactlyAsync(length, cancellation);
    int size = BinaryPrimitives.ReadInt32LittleEndian(length);
    if (size <= 0 || size > limit)
      throw new IOException("Invalid profile message size.");
    byte[] payload = new byte[size];
    await stream.ReadExactlyAsync(payload, cancellation);
    return payload;
  }

  public async ValueTask DisposeAsync() {
    await stop.CancelAsync();
    await serving;
    stop.Dispose();
  }
}
