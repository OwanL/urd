using Urd.Backend.Tests.Support;
using Xunit;

namespace Urd.Backend.Tests.Hosting;

public sealed class ToolCallDisplayRoutesFixture : IAsyncLifetime {
  private TemporaryDatabase? database;
  private RunningServer? server;

  internal TemporaryDatabase Database => database!;
  internal RunningServer Server => server!;

  public async Task InitializeAsync() {
    var newDatabase = new TemporaryDatabase();
    database = newDatabase;
    var newServer = new RunningServer(RunningServer.OptionsFor(newDatabase));
    server = newServer;
    await newServer.WaitForReadyAsync();
  }

  public async Task DisposeAsync() {
    try {
      if (server is { } runningServer)
        await runningServer.DisposeAsync();
    } finally {
      database?.Dispose();
    }
  }
}
