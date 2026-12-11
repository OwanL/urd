using Microsoft.Data.Sqlite;
using Urd.Backend.Tests.Support;
using Urd.Core.Providers;
using Urd.Core.Storage;
using Xunit;

namespace Urd.Backend.Tests.Storage;

public sealed class ProviderStorageTests {
  [Fact]
  public void CredentialMutationRollsBackOnCommitFailure() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestProfileSecrets.Open(database.Path);
    var connection = new ProviderConnection(Guid.NewGuid(), "Synthetic", ProviderRoute.ChatGpt,
        LlmApi.OpenAIResponses, new Uri("https://provider.example.invalid/"), AuthenticationMethod.OAuth);
    var registration = new ProviderRegistration("synthetic-client", "synthetic-subject", "test@example.invalid");
    var originalCredentials = new ProviderCredentials(null, "old-access", "old-refresh", "old-id",
        new DateTimeOffset(2026, 11, 8, 12, 0, 0, TimeSpan.Zero), ["openid"]);
    ProviderState state = store.Providers.Add(connection);
    state = store.Providers.SetCredentials(connection.Id, state.Generation, registration, originalCredentials);
    StoredProviderRow original = Assert.Single(StoredProviders.Read(database));
    Assert.Null(original.Credentials);
    Assert.NotNull(original.CredentialsProtected);
    Assert.NotEmpty(original.CredentialsProtected);
    Assert.Equal(-1, original.CredentialsProtected.AsSpan().IndexOf(System.Text.Encoding.UTF8.GetBytes("old-access")));
    ProviderCredentials replacement = originalCredentials with { AccessToken = "new-access" };
    database.Execute("""
      CREATE TABLE test_parent (id INTEGER PRIMARY KEY);
      CREATE TABLE test_child (parent_id INTEGER REFERENCES test_parent(id) DEFERRABLE INITIALLY DEFERRED);
      CREATE TRIGGER fail_provider AFTER UPDATE ON provider_connections
      BEGIN INSERT INTO test_child VALUES (1); END;
      """);

    Assert.Throws<SqliteException>(() => store.Providers.SetCredentials(
        connection.Id, state.Generation, registration, replacement));
    StoredProviderRow rolledBack = Assert.Single(StoredProviders.Read(database));
    Assert.Equal(original with { CredentialsProtected = null }, rolledBack with { CredentialsProtected = null });
    Assert.Equal(original.CredentialsProtected, rolledBack.CredentialsProtected);

    database.Execute("DROP TRIGGER fail_provider;");
    ProviderState saved = store.Providers.SetCredentials(
        connection.Id, state.Generation, registration, replacement);
    Assert.Equal("new-access", saved.Credentials!.AccessToken);
    StoredProviderRow updated = Assert.Single(StoredProviders.Read(database));
    Assert.Null(updated.Credentials);
    Assert.NotNull(updated.CredentialsProtected);
    Assert.False(original.CredentialsProtected.SequenceEqual(updated.CredentialsProtected));
  }
}
