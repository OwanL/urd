using System.Text.Json;
using Urd.Backend.Tests.Support;
using Urd.Server;
using Xunit;
using static Urd.Backend.Tests.Support.TestAsync;

namespace Urd.Backend.Tests.Hosting;

public sealed class TestServerProcessTests {
  [Fact]
  public async Task RunningServerIgnoresInheritedSupervisorConfiguration() {
    using var database = new TemporaryDatabase("urd-running-server-isolation");
    string root = Path.GetDirectoryName(database.Path)!;
    string statePath = Path.Combine(root, "supervisor.json");
    new BuildHostStateStore(statePath).Update(_ => new BuildHostState("synthetic-build"));
    File.Delete(statePath + ".lock");
    byte[] stateBefore = await File.ReadAllBytesAsync(statePath);
    var environment = new Dictionary<string, string> {
      [BuildHostProtocol.State] = statePath,
      [BuildHostProtocol.BuildsRoot] = root,
      [BuildHostProtocol.BuildId] = "synthetic-build",
      [BuildHostProtocol.Pid] = Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture)
    };
    await using var server = new ServerProcess(["--test-running-server", "--data-root", root, "--port", "0"], environment);
    Uri origin = await server.WaitForReadyAsync();
    using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false }) {
      BaseAddress = origin, Timeout = TestTimeout
    };
    client.DefaultRequestHeaders.Add("X-Urd-Client", "browser");
    using JsonDocument status = JsonDocument.Parse(await client.GetStringAsync("/api/builds"));
    Assert.False(status.RootElement.GetProperty("supervised").GetBoolean());
    Assert.False(File.Exists(statePath + ".lock"));
    Assert.Equal(stateBefore, await File.ReadAllBytesAsync(statePath));
  }

  [Fact]
  public async Task ChildUsesSyntheticProtectorWithoutCreatingAProfileKeyBinding() {
    using var database = new TemporaryDatabase("urd-test-server");
    await using var server = new ServerProcess(["--data-root", Path.GetDirectoryName(database.Path)!, "--port", "0"]);
    Uri origin = await server.WaitForReadyAsync();
    using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false }) {
      BaseAddress = origin, Timeout = TestTimeout
    };
    client.DefaultRequestHeaders.Add("X-Urd-Client", "browser");
    using JsonDocument status = JsonDocument.Parse(await client.GetStringAsync("/api/profile-secrets"));
    Assert.Equal("available", status.RootElement.GetProperty("state").GetString());
    Assert.Equal(0L, database.Scalar("SELECT COUNT(*) FROM profile_key_binding;")); // raw-sql: Inspect the child's committed rows without opening another store.
  }
}
