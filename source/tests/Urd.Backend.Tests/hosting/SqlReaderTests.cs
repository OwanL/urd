using System.Net.Sockets;
using System.Text.Json;
using Urd.Backend.Tests.Support;
using Urd.Server;
using Xunit;

namespace Urd.Backend.Tests.Hosting;

public sealed class SqlReaderTests {
  [Fact]
  public async Task BusyDisconnectAndShutdownReleaseTheReaderBeforeAnotherQuery() {
    if (!ProfileDiscovery.Supported)
      return;
    using var profile = new TemporaryDatabase();
    string root = Path.GetDirectoryName(profile.Path)!;
    profile.Execute("CREATE TABLE sample(x); INSERT INTO sample VALUES (42);");
    using var lease = new FileStream(Path.Combine(root, "urd.lock"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
#pragma warning disable S3869 // The fixture owns the lease until all queries complete.
    int fd = lease.SafeFileHandle.DangerousGetHandle().ToInt32();
#pragma warning restore S3869
    var reader = new SqlReader(root);
    using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
    listener.Bind(LinuxProfileLease.Endpoint(root));
    listener.Listen();
    using var caller = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
    await caller.ConnectAsync(listener.LocalEndPoint!);
    using var client = await listener.AcceptAsync();
    using var stopping = new CancellationTokenSource();
    const string slow = "WITH RECURSIVE r(x) AS (VALUES(1) UNION ALL SELECT x+1 FROM r) SELECT sum(x) FROM r";
    const string fast = "SELECT x FROM sample";
    Task<string> first = Run(slow, stopping.Token);
    Assert.Contains("already running", await Run(fast), StringComparison.Ordinal);
    await stopping.CancelAsync();
    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
    Assert.Contains("[[42]]", await Run(fast), StringComparison.Ordinal);
    Assert.Contains("execution limit", await Run(slow), StringComparison.Ordinal);
    Task<string> interrupted = Run(slow);
    caller.Dispose();
    Assert.Contains("ended before", await interrupted, StringComparison.Ordinal);

    async Task<string> Run(string query, CancellationToken cancellation = default) {
      byte[] request = JsonSerializer.SerializeToUtf8Bytes(new[] { "sql", "profile", query, "", "" });
      byte[] reply = await reader.QueryAsync(client, fd, request, cancellation);
      return System.Text.Encoding.UTF8.GetString(reply);
    }
  }
}
