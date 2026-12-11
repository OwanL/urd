using Urd.Backend.Tests.Support;
using Urd.Core.Providers;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Xunit;

namespace Urd.Backend.Tests.Storage;

public sealed class PromptQueueCredentialTests {
  [Fact]
  public void CorruptProviderCredentialsDoNotClaimQueuedPrompt() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestProfileSecrets.Open(database.Path);
    Guid sessionId = Guid.NewGuid();
    store.Sessions.CreatePrimary(sessionId, Path.GetDirectoryName(database.Path));
    var connection = TestLlmSelection.Default.Connection with { Authentication = AuthenticationMethod.ApiKey };
    ProviderState state = store.Providers.Add(connection);
    store.Providers.SetCredentials(connection.Id, state.Generation, null, new("synthetic-key", null, null, null, null, []));
    byte[] saved = Assert.IsType<byte[]>(database.Scalar("SELECT credentials_protected FROM provider_connections;")); // raw-sql: Keep the exact ciphertext to restore after fault injection.
    var submission = new UserMessageSubmission(Guid.NewGuid(), 0, "Keep this queued", TestLlmSelection.Create(connection));
    store.PromptQueue.Enqueue(sessionId, submission);
    database.Execute("UPDATE provider_connections SET credentials_protected = x'01';");

    Assert.Null(store.PromptQueue.Admit(sessionId, 0, activeRun: null).First);
    Assert.Equal(PromptQueueStatus.Queued, store.PromptQueue.ReadReceipt(sessionId, submission.SubmissionId)!.Status);
    Assert.Equal(new byte[] { 1 }, Assert.IsType<byte[]>(database.Scalar("SELECT credentials_protected FROM provider_connections;"))); // raw-sql: Confirm admission left the corrupt ciphertext untouched.

    database.Execute($"UPDATE provider_connections SET credentials_protected = x'{Convert.ToHexString(saved)}';");
    Assert.NotNull(store.PromptQueue.Admit(sessionId, 0, activeRun: null).First);
  }

  [Theory]
  [InlineData(AuthenticationMethod.ApiKey)]
  [InlineData(AuthenticationMethod.OAuth)]
  [InlineData(AuthenticationMethod.None)]
  public void UnavailableVaultLeavesAuthenticatedPromptsUnclaimedAcrossRestart(AuthenticationMethod authentication) {
    using var database = new TemporaryDatabase();
    Guid sessionId = Guid.NewGuid();
    var selection = TestLlmSelection.Create(TestLlmSelection.Default.Connection with { Authentication = authentication });
    var submission = new UserMessageSubmission(Guid.NewGuid(), 0, "Synthetic queued prompt", selection);
    using (UrdStore store = UrdStore.Open(database.Path)) {
      store.Sessions.CreatePrimary(sessionId, Path.GetDirectoryName(database.Path));
      store.PromptQueue.Enqueue(sessionId, submission);
      var result = store.PromptQueue.Admit(sessionId, 0, activeRun: null);
      if (authentication == AuthenticationMethod.None) {
        Assert.NotNull(result.First);
        Assert.Equal(result.First, store.UserMessages.ReadReceipt(sessionId, submission.SubmissionId));
        Assert.Null(store.PromptQueue.Admit(sessionId, 0, activeRun: null).First);
        return;
      }
      Assert.Null(result.First);
      Assert.True(result.More);
      Assert.Equal(PromptQueueStatus.Queued, store.PromptQueue.ReadReceipt(sessionId, submission.SubmissionId)!.Status);
      Assert.Single(store.PromptQueue.ReadEntries(sessionId));
    }

    using UrdStore reopened = TestProfileSecrets.Open(database.Path);
    var admitted = reopened.PromptQueue.Admit(sessionId, 0, activeRun: null).First;
    Assert.NotNull(admitted);
    Assert.Equal(admitted, reopened.UserMessages.ReadReceipt(sessionId, submission.SubmissionId));
    Assert.Null(reopened.PromptQueue.Admit(sessionId, 0, activeRun: null).First);
  }
}
