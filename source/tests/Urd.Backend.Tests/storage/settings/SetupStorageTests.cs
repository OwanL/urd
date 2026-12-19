using Urd.Backend.Tests.Support;
using Urd.Core.Preferences;
using Urd.Core.Providers;
using Urd.Core.Storage;
using Xunit;

namespace Urd.Backend.Tests.Storage;

public sealed class SetupStorageTests {
  [Theory]
  [InlineData(null, false)]
  [InlineData(LlmApi.AnthropicMessages, true)]
  public void CopilotAssignmentCountsTowardSetupOnlyWithAValidProtocol(LlmApi? api, bool eligible) {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestProfileSecrets.Open(database.Path);
    var connection = new ProviderConnection(Guid.NewGuid(), "Copilot", ProviderRoute.GitHubCopilot,
        LlmApi.OpenAIResponses, new Uri("https://api.individual.githubcopilot.com/"), AuthenticationMethod.OAuth);
    store.Providers.Add(connection);
    ProviderState state = store.Providers.SetCredentials(connection.Id, 0, new("fixture", "account", null),
        new(null, "synthetic-copilot-access", "synthetic-github-access", null, DateTimeOffset.UtcNow.AddHours(1), []));
    Assert.True(store.Providers.SaveCatalog(connection.Id, state.Generation, new(connection.Id, DateTimeOffset.UtcNow,
        [new("summary-model", "Summary model", Api: api), new("other-model", "Other model", Api: LlmApi.OpenAIResponses)])));
    var assignment = new ConfiguredModel(connection.Id, "summary-model");
    store.Preferences.Update(current => current with {
      ModelChoices = new() { Small = [assignment], Medium = [assignment], Large = [assignment] }
    });

    SetupStatus status = store.CheckSetup(complete: false, _ => true);
    Assert.True(status.HasProvider);
    Assert.Equal(eligible, status.HasModelBuckets);
  }

  [Fact]
  public async Task CompletionDoesNotBlockStorageDuringProbeAndRetriesAfterDirectoryChanges() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    string existing = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(database.Path)!, "existing")).FullName;
    string missing = Path.Combine(existing, "missing");
    var connection = new ProviderConnection(Guid.NewGuid(), "Synthetic", ProviderRoute.Custom,
        LlmApi.OpenAIResponses, new Uri("https://provider.example.invalid/"), AuthenticationMethod.None);
    ProviderState provider = store.Providers.Add(connection);
    Assert.True(store.Providers.SaveCatalog(connection.Id, provider.Generation,
        new ProviderModelCatalog(connection.Id, DateTimeOffset.UtcNow, [new ProviderModel("model", "Model")])));
    var assignment = new ConfiguredModel(connection.Id, "model");
    store.Preferences.Update(current => current with {
      SavedWorkingDirectory = existing,
      ModelChoices = new() { Small = [assignment], Medium = [assignment], Large = [assignment] }
    });

    var probing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var resume = new ManualResetEventSlim();
    // The directory probe blocks until the concurrent storage operation completes.
    // Give it its own thread rather than queuing it behind other blocked pool work.
    Task<SetupStatus> completion = Task.Factory.StartNew(() => store.CheckSetup(complete: true, directory => {
      bool exists = Directory.Exists(directory);
      if (directory == existing) {
        probing.TrySetResult();
        if (!resume.Wait(TimeSpan.FromSeconds(20)))
          throw new TimeoutException("Setup's directory probe was not released.");
      }
      return exists;
    }), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    Task concurrentWork = Task.Run(async () => {
      await probing.Task.WaitAsync(TimeSpan.FromSeconds(5));
      Assert.False(store.IsSetupComplete());
      store.Preferences.Update(current => current with { SavedWorkingDirectory = missing });
    });
    try {
      await concurrentWork.WaitAsync(TimeSpan.FromSeconds(10));
    } finally {
      resume.Set();
      await Task.WhenAll(completion, concurrentWork);
    }

    Assert.Equal(new SetupStatus(false, true, true, false), await completion);
    Assert.False(store.IsSetupComplete());
  }
}
