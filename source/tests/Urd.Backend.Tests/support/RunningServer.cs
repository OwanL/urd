using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.AI;
using Urd.Core.Preferences;
using Urd.Core.Providers;
using Urd.Core.Security;
using Urd.Core.Storage;
using Urd.Server;
using static Urd.Backend.Tests.Support.TestAsync;

namespace Urd.Backend.Tests.Support;

// Owns a real Kestrel run, including startup failure and its shutdown barrier.
internal sealed class RunningServer : IAsyncDisposable {
  private readonly CancellationTokenSource stopping;
  private readonly TaskCompletionSource<Uri> ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
  private readonly Task run;
  private bool completionObserved, disposed;

  internal RunningServer(ServerOptions options, Action<Uri>? onReady = null,
      Func<IChatClient>? createClient = null, Func<UrdStore, Func<Uri>, ProviderManager>? createProviders = null,
      IDataProtector? mcpCredentialProtector = null, IProfileSecretProtector? testProfileProtector = null,
      IProfileKeyVault? keyVault = null, CancellationToken cancellationToken = default) {
    stopping = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    Client = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { Timeout = TestTimeout };
    Func<IChatClient>? clientFactory = createProviders is not null && createClient is null ? null :
        () => PrepassTolerantChatClient.WrapIfNeeded(createClient?.Invoke() ?? new FakeChatClient());
    IProfileSecretProtector? protector = keyVault is null ? testProfileProtector ?? TestProfileSecrets.Protector : null;
    run = Program.RunServerAsync(options, (origin, lanHosting) => {
      LanHosting = lanHosting;
      onReady?.Invoke(origin);
      ready.TrySetResult(origin);
    }, clientFactory, stopping.Token, createProviders, mcpCredentialProtector: mcpCredentialProtector,
        keyVault: keyVault, testProfileProtector: protector,
        createBuildManagement: (dataRoot, activeSessions, requestShutdown) => new BuildManagement(
            dataRoot, activeSessions, requestShutdown, statePath: null, buildsRoot: null, sourceRoot: null,
            buildId: null, attemptId: null, supervisorBuildId: null));
  }

  internal static ServerOptions OptionsFor(TemporaryDatabase database) {
    TestStore.Prepare(database);
    return new(Path.GetDirectoryName(database.Path)!, 0);
  }

  internal static ServerOptions OptionsForIsolatedWorkspace(TemporaryDatabase database) {
    string workspace = Path.Combine(Path.GetDirectoryName(database.Path)!, "workspace");
    Directory.CreateDirectory(workspace);
    using UrdStore store = TestStore.Open(database);
    new PreferenceManager(store).SetWorkingDirectory(workspace);
    return OptionsFor(database);
  }

  internal LanHosting? LanHosting { get; private set; }
  internal HttpClient Client { get; }
  internal bool IsReady => ready.Task.IsCompletedSuccessfully;

  internal async Task<Uri> WaitForReadyAsync() {
    Task first = await Task.WhenAny(ready.Task, run).WaitAsync(TestTimeout, CancellationToken.None);
    if (first == run || run.IsCompleted) {
      await WaitForCompletionAsync();
      throw new InvalidOperationException("The server stopped before readiness could be used.");
    }

    Uri origin = await ready.Task;
    Client.BaseAddress = origin;
    return origin;
  }

  internal async Task WaitForCompletionAsync() {
    try {
      await run.WaitAsync(TestTimeout, CancellationToken.None);
    } finally {
      completionObserved = run.IsCompleted;
    }
  }

  internal void Cancel() => stopping.Cancel();

  public async ValueTask DisposeAsync() {
    if (disposed)
      return;

    await stopping.CancelAsync();
    try {
      await run.WaitAsync(TestTimeout, CancellationToken.None);
    } catch when (completionObserved && run.IsCompleted) {
      // A failure explicitly awaited by the test need not be thrown a second time during cleanup.
    } finally {
      // A timeout is not a join: keep borrowed resources alive underneath unfinished work.
      if (run.IsCompleted) {
        Client.Dispose();
        stopping.Dispose();
        disposed = true;
      }
    }
  }
}
