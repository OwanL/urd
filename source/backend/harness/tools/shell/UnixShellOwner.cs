using System.Net.Sockets;

namespace Urd.Core.Tools;

internal sealed record UnixShellOwner(Stream Lifetime, StreamReader Status, Stream Output, Task Cleanup,
    IDisposable? Process = null) : IDisposable {
  internal void Stop() {
    if (Lifetime is not NetworkStream socket) {
      Lifetime.Dispose();
      return;
    }
    // Keep the read half open for the supervisor's cleanup acknowledgement.
    try { socket.Socket.Shutdown(SocketShutdown.Send); }
    catch (Exception error) when (error is SocketException or ObjectDisposedException) {
      // A disconnected owner must still be confirmed by Cleanup.
    }
  }

  public void Dispose() {
    Lifetime.Dispose();
    Process?.Dispose();
  }
}
