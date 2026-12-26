using System.Buffers.Binary;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Urd.Server;

// Discovery is optional. The socket name locates a candidate; only the OS can establish ownership.
internal sealed class ProfileDiscovery : IAsyncDisposable {
  internal const byte Version = 4;
  // Leave space for stdin and JSON escaping. SQL retains its smaller isolated reader limit.
  private const int MaximumFrame = 128 * 1024;
  private static readonly TimeSpan OperationTimeout = TimeSpan.FromSeconds(125);
  internal const int MaximumRequest = 16 * 1024;
  internal const int MaximumResponse = 64 * 1024;
  private const int ReplyBytes = 7; // version, loopback port, file descriptor hint
  private readonly CancellationTokenSource stop;
  private readonly Task serving;

  private ProfileDiscovery(ProfileChannel listener, FileStream lease, int port, ProfileOperations operations, CancellationToken stopping) {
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
      ProfileOperations operations, CancellationToken stopping) {
    if (!Supported || stopping.IsCancellationRequested)
      return null;
    ProfileChannel? listener = null;
    try {
      if (OperatingSystem.IsMacOS() && !DarwinProfileLease.Owns(root, Environment.ProcessId))
        return null;
      listener = new ProfileChannel(root);
      return new ProfileDiscovery(listener, lease, port, operations, stopping);
    } catch (Exception error) when (error is SocketException or NotSupportedException or EntryPointNotFoundException or IOException or UnauthorizedAccessException) {
      listener?.Dispose();
      return null;
    }
  }

  private static async Task ServeAsync(ProfileChannel listener, byte[] reply, ProfileOperations operations, CancellationToken stopping) {
    // Leave capacity for status/open and the isolated SQL reader during long provider requests.
    using var slots = new SemaphoreSlim(2);
    using (listener) {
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
            // Allow the client its full one-second verification budget before reading the request.
            deadline.CancelAfter(TimeSpan.FromSeconds(2));
            await stream.WriteAsync(reply, deadline.Token);
            byte[] frame = await ReadAsync(stream, MaximumFrame, deadline.Token);
            if (JsonSerializer.Deserialize<ProfileRequest>(frame) is not { Arguments.Length: > 0 } request ||
                request.Arguments.Contains(null) || request.Input is not null && Encoding.UTF8.GetByteCount(request.Input) > MaximumRequest)
              continue;
            deadline.Token.ThrowIfCancellationRequested();
            deadline.CancelAfter(TimeSpan.FromSeconds(2));
            byte[] result;
            if (request.Arguments is ["sql", ..]) {
              byte[] query = JsonSerializer.SerializeToUtf8Bytes(request.Arguments);
              if (request.Input is not null || query.Length > MaximumRequest)
                continue;
              result = await operations.Sql.QueryAsync(stream, BinaryPrimitives.ReadInt32LittleEndian(reply.AsSpan(3)), query, stopping);
            } else if (await slots.WaitAsync(0, stopping)) {
              try {
                deadline.CancelAfter(OperationTimeout);
                result = await operations.RunAsync(request, deadline.Token);
              } finally {
                slots.Release();
              }
            } else {
              result = ProfileOperations.Failure("Profile commands are busy. Try again later.");
            }
            if (result.Length <= MaximumResponse) {
              await WriteAsync(stream, result, deadline.Token);
              await WaitForClientAsync(stream, deadline);
            }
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

  // Darwin loses LOCAL_PEERPID on disconnect. Keep the pipe live until the client
  // has verified the final reply and closed its end. Never accept a second request.
  private static async Task WaitForClientAsync(Stream stream, CancellationTokenSource deadline) {
    deadline.CancelAfter(TimeSpan.FromSeconds(2));
    if (await stream.ReadAsync(new byte[1], deadline.Token) != 0)
      throw new IOException("Unexpected data after the profile reply.");
  }

  internal static async Task<(Uri Origin, string? Result)?> QueryAsync(string root, string[] args, string? input = null) {
    if (!Supported)
      return null;
    // Keep the socket handshake short even on a cold start. Nothing is sent before verification.
    byte[]? request = args is ["status" or "open"] ? null : JsonSerializer.SerializeToUtf8Bytes(new ProfileRequest(args, input));
    if (request?.Length > MaximumFrame)
      throw new CliException($"Request exceeds {MaximumFrame / 1024} KiB after JSON encoding. Nothing was sent. Shorten the arguments.");
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(1));
    try {
      using var stream = await ProfileChannel.ConnectAsync(root, deadline.Token);
      byte[] reply = new byte[ReplyBytes];
      await stream.ReadExactlyAsync(reply, deadline.Token);
      int port = BinaryPrimitives.ReadUInt16LittleEndian(reply.AsSpan(1));
      int fd = BinaryPrimitives.ReadInt32LittleEndian(reply.AsSpan(3));
      if (reply[0] != Version || port == 0 || fd < 0 || !ProfileChannel.Verify(stream, root, fd) || deadline.IsCancellationRequested)
        return null;
      var origin = new Uri($"http://127.0.0.1:{port}");
      if (request is null)
        return (origin, null);

      deadline.CancelAfter(TimeSpan.FromSeconds(2));
      await WriteAsync(stream, request, deadline.Token);
      if (args is not ["sql", ..])
        deadline.CancelAfter(OperationTimeout);
      byte[] result = await ReadAsync(stream, MaximumResponse, deadline.Token);
      using var document = JsonDocument.Parse(result);
      if (!ProfileChannel.Verify(stream, root, fd) || deadline.IsCancellationRequested)
        return null;
      return (origin, document.RootElement.GetRawText());
    } catch (Exception error) when (error is SocketException or NotSupportedException or EntryPointNotFoundException
        or IOException or UnauthorizedAccessException or JsonException or OperationCanceledException) {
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
