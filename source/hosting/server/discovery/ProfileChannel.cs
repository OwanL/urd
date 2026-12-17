using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Urd.Server;

// Local IPC only. The name locates a candidate, never authorizes a request.
internal sealed class ProfileChannel : IDisposable {
  private const PipeOptions Options = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;
  private static readonly HashSet<string> localNames = new(StringComparer.Ordinal);
  private readonly Socket? socket;
  private readonly string? name;
  private NamedPipeServerStream? first;

  internal ProfileChannel(string root, string? generation = null) {
    if (!OperatingSystem.IsLinux()) {
      name = PipeName(root, generation);
      if (OperatingSystem.IsMacOS()) {
        // On Unix FirstPipeInstance blocks recovery after a crash leaves a stale socket.
        // The lease excludes other servers. Prevent duplicate listeners inside this process too.
        lock (localNames) {
          if (localNames.Contains(name))
            throw new IOException("Profile listener already active.");
          first = CreatePipe();
          localNames.Add(name);
        }
      } else {
        first = CreatePipe(PipeOptions.FirstPipeInstance);
      }
      return;
    }
    socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
    try {
      socket.Bind(Endpoint(root, generation));
      socket.Listen(4);
    } catch {
      socket.Dispose();
      throw;
    }
  }

  private static UnixDomainSocketEndPoint Endpoint(string root, string? generation) => generation is null
      ? LinuxProfileLease.Endpoint(root) : new($"\0urd.host.{generation}");

  private static string PipeName(string root, string? generation) {
    string pipe = generation is null ? $"urd.{DirectoryId(root)}" : $"urd.host.{generation}";
    if (!OperatingSystem.IsMacOS())
      return pipe;
    // The shell, Finder and service manager may have different TMPDIR values.
    const int userTemporaryDirectory = 65537;
    byte[] directory = new byte[104]; // Darwin sockaddr_un.sun_path
    nuint length = confstr(userTemporaryDirectory, directory, (nuint)directory.Length);
    if (length is 0 or > 104)
      throw new IOException("No local user pipe directory.");
    return Path.Combine(System.Text.Encoding.UTF8.GetString(directory, 0, (int)length - 1), pipe);
  }

  private static string DirectoryId(string root) => OperatingSystem.IsWindows()
      ? WindowsProfileLease.Identity(root) : UnixCommandFiles.DirectoryId(root);

  internal static bool SameDirectory(string root, string other) {
    try {
      return OperatingSystem.IsLinux() ? LinuxProfileLease.SameDirectory(root, other) : DirectoryId(root) == DirectoryId(other);
    } catch (Exception error) when (error is IOException or UnauthorizedAccessException) {
      return false;
    }
  }

  private NamedPipeServerStream CreatePipe(PipeOptions flags = PipeOptions.None) =>
      new(name!, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, Options | flags);

  internal async Task<Stream> AcceptAsync(CancellationToken cancellation) {
    if (socket is not null)
      return new NetworkStream(await socket.AcceptAsync(cancellation), ownsSocket: true);
    var pipe = Interlocked.Exchange(ref first, null) ?? CreatePipe();
    try {
      while (true) {
        try {
          await pipe.WaitForConnectionAsync(cancellation);
          return pipe;
        } catch (UnauthorizedAccessException) when (OperatingSystem.IsMacOS()) {
          // Unix enforces CurrentUserOnly after accept. Rejecting a foreign peer must not withdraw discovery.
          cancellation.ThrowIfCancellationRequested();
        }
      }
    } catch {
      await pipe.DisposeAsync();
      throw;
    }
  }

  internal static async Task<Stream> ConnectAsync(string root, string? generation, CancellationToken cancellation) {
    if (OperatingSystem.IsLinux()) {
      var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
      try {
        await client.ConnectAsync(Endpoint(root, generation), cancellation);
        return new NetworkStream(client, ownsSocket: true);
      } catch {
        client.Dispose();
        throw;
      }
    }
    var pipe = new NamedPipeClientStream(".", PipeName(root, generation), PipeDirection.InOut, Options, TokenImpersonationLevel.Identification);
    try {
      await pipe.ConnectAsync(cancellation);
      return pipe;
    } catch {
      await pipe.DisposeAsync();
      throw;
    }
  }

  internal static int Peer(Stream connection) {
    if (connection is NetworkStream stream)
      return LinuxProfileLease.Peer(stream.Socket);
    var pipe = (PipeStream)connection;
    if (OperatingSystem.IsMacOS()) {
      const int localPeerPid = 2;
      int size = sizeof(int);
      return getsockopt(pipe.SafePipeHandle, 0, localPeerPid, out int peer, ref size) == 0 && size == sizeof(int) ? peer : 0;
    }
    bool ok = pipe is NamedPipeServerStream ? GetNamedPipeClientProcessId(pipe.SafePipeHandle, out int pid)
        : GetNamedPipeServerProcessId(pipe.SafePipeHandle, out pid);
    return ok ? pid : 0;
  }

  internal static bool Verify(Stream connection, string root, int descriptor, bool hostLease = false) =>
      connection is NetworkStream stream ? LinuxProfileLease.Verify(stream.Socket, root, descriptor, hostLease)
          : Owns(root, Peer(connection), descriptor, hostLease);

  internal static bool Owns(string root, int pid, int descriptor, bool hostLease = false) {
    if (pid <= 0 || descriptor < 0)
      return false;
    if (OperatingSystem.IsWindows())
      return WindowsProfileLease.Owns(root, pid, descriptor, hostLease);
    if (OperatingSystem.IsMacOS())
      return DarwinProfileLease.Owns(root, pid, hostLease);
    return !hostLease && LinuxProfileLease.OwnsProfile(root, pid, descriptor);
  }

  public void Dispose() {
    socket?.Dispose();
    first?.Dispose();
    if (OperatingSystem.IsMacOS() && name is not null) {
      lock (localNames)
        localNames.Remove(name);
    }
  }

  [DllImport("kernel32.dll")]
  private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out int pid);

  [DllImport("kernel32.dll")]
  private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out int pid);

  [DllImport("libc")]
  private static extern nuint confstr(int name, [Out] byte[] buffer, nuint length);

  [DllImport("libc")]
  private static extern int getsockopt(SafePipeHandle pipe, int level, int option, out int value, ref int length);
}
