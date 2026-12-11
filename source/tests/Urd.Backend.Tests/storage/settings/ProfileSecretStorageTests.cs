using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Urd.Backend.Tests.Support;
using Urd.Core.Providers;
using Urd.Core.Security;
using Urd.Core.Storage;
using Xunit;

namespace Urd.Backend.Tests.Storage;

public sealed class ProfileSecretStorageTests {
  private const string LegacyJson = """{"ApiKey":"synthetic-legacy","Scopes":[]}""";

  [Fact]
  public void Schema70UpgradeCanRetryWithoutLosingLegacyData() {
    using var database = new TemporaryDatabase();
    ProviderConnection connection = Connection(AuthenticationMethod.ApiKey);
    using (UrdStore store = UrdStore.Open(database.Path))
      store.Providers.Add(connection);
    database.RemoveProfileSecretSchema();
    SeedLegacyCredentials(database, connection.Id, LegacyJson);
    database.Execute("PRAGMA user_version = 70; CREATE VIEW profile_key_binding AS SELECT 1;");

    Assert.Throws<SqliteException>(() => UrdStore.Open(database.Path));
    Assert.Equal(70L, database.Scalar("PRAGMA user_version;")); // raw-sql: schema step and version update must roll back
    Assert.Null(database.Scalar("SELECT 1 FROM pragma_table_info('provider_connections') WHERE name = 'credentials_protected';")); // raw-sql: the first ALTER rolls back too
    database.Execute("DROP VIEW profile_key_binding;");

    using UrdStore upgraded = UrdStore.Open(database.Path);
    Assert.Equal(TemporaryDatabase.CurrentSchemaVersion, database.Scalar("PRAGMA user_version;")); // raw-sql: retry advances the same profile
    Assert.Null(upgraded.ProfileSecrets.ReadKeyBinding());
    Assert.False(upgraded.ProfileSecrets.HasProtectedSecrets());
    ProviderState state = upgraded.Providers.Get(connection.Id);
    Assert.NotNull(state.CredentialsFailure);
    Assert.Null(state.Credentials);
    StoredProviderRow raw = Assert.Single(StoredProviders.Read(database));
    Assert.Equal(LegacyJson, raw.Credentials);
    Assert.Null(raw.CredentialsProtected);
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public void Schema72UpgradeDefaultsExistingBindingsToNative(bool bound) {
    using var database = new TemporaryDatabase();
    ProfileKeyBinding binding = Binding();
    using (UrdStore store = UrdStore.Open(database.Path)) {
      if (bound) {
        store.ProfileSecrets.BindKey(binding);
        store.ProfileSecrets.MarkCookiesProtected();
      }
    }
    database.RemoveProfileKeyBackend();
    database.Execute("PRAGMA user_version = 72;");

    using UrdStore upgraded = UrdStore.Open(database.Path);
    Assert.Equal(TemporaryDatabase.CurrentSchemaVersion, database.Scalar("PRAGMA user_version;")); // raw-sql: confirm the migration commits the schema version for both fixtures.
    if (!bound) {
      Assert.Null(upgraded.ProfileSecrets.ReadKeyBinding());
      return;
    }
    ProfileKeyBinding retained = Assert.IsType<ProfileKeyBinding>(upgraded.ProfileSecrets.ReadKeyBinding());
    Assert.Equal(binding.ProfileId, retained.ProfileId);
    Assert.Equal(binding.SlotId, retained.SlotId);
    Assert.Equal(binding.Fingerprint, retained.Fingerprint);
    Assert.Equal(ProfileKeyBackend.Native, retained.Backend);
    Assert.True(upgraded.ProfileSecrets.CookiesProtected());
    Assert.Equal("native", database.Scalar("SELECT backend FROM profile_key_binding;")); // raw-sql: verify the migration persisted the discriminator, not just the reader's interpretation.
  }

  [Fact]
  public void Schema72UpgradeFailurePreservesBindingAndCanRetry() {
    using var database = new TemporaryDatabase();
    ProfileKeyBinding binding = Binding();
    using (UrdStore store = UrdStore.Open(database.Path)) {
      store.ProfileSecrets.BindKey(binding);
      store.ProfileSecrets.MarkCookiesProtected();
    }
    // A conflicting column forces the migration to fail before its version is committed.
    database.RemoveProfileKeyBackend();
    database.Execute("ALTER TABLE profile_key_binding ADD COLUMN backend TEXT; PRAGMA user_version = 72;");
    Assert.Throws<SqliteException>(() => UrdStore.Open(database.Path));
    Assert.Equal(72L, database.Scalar("PRAGMA user_version;")); // raw-sql: the failed migration must leave the previous schema version intact.
    Assert.Equal(binding.ProfileId.ToString("D"), database.Scalar("SELECT profile_id FROM profile_key_binding;")); // raw-sql: UrdStore cannot open this fixture until the conflict is removed.
    Assert.Equal(1L, database.Scalar("SELECT cookies_protected FROM profile_key_binding;")); // raw-sql: confirm the cookie marker survives before repairing the fixture.

    database.RemoveProfileKeyBackend();
    using UrdStore upgraded = UrdStore.Open(database.Path);
    ProfileKeyBinding retained = Assert.IsType<ProfileKeyBinding>(upgraded.ProfileSecrets.ReadKeyBinding());
    Assert.Equal(binding.ProfileId, retained.ProfileId);
    Assert.Equal(binding.SlotId, retained.SlotId);
    Assert.Equal(binding.Fingerprint, retained.Fingerprint);
    Assert.Equal(ProfileKeyBackend.Native, retained.Backend);
    Assert.True(upgraded.ProfileSecrets.CookiesProtected());
    Assert.Equal(TemporaryDatabase.CurrentSchemaVersion, database.Scalar("PRAGMA user_version;")); // raw-sql: the retry must advance the same database to the new version.
  }

  [Theory]
  [InlineData(ProfileKeyBackend.Native, ProfileKeyBackend.SystemdCredentialV1)]
  [InlineData(ProfileKeyBackend.SystemdCredentialV1, ProfileKeyBackend.Native)]
  public void BindingBackendIsImmutable(ProfileKeyBackend original, ProfileKeyBackend replacement) {
    using var database = new TemporaryDatabase();
    ProfileKeyBinding binding = Binding() with { Backend = original };
    using (UrdStore store = UrdStore.Open(database.Path)) {
      store.ProfileSecrets.BindKey(binding);
      store.ProfileSecrets.BindKey(binding);
      Assert.Equal(ProfileSecretFailure.InvalidData, Assert.Throws<ProfileSecretException>(() =>
          store.ProfileSecrets.BindKey(binding with { Backend = replacement })).Failure);
    }
    using UrdStore reopened = UrdStore.Open(database.Path);
    ProfileKeyBinding retained = Assert.IsType<ProfileKeyBinding>(reopened.ProfileSecrets.ReadKeyBinding());
    Assert.Equal(original, retained.Backend);
    Assert.Equal(binding.ProfileId, retained.ProfileId);
    Assert.Equal(binding.SlotId, retained.SlotId);
    Assert.Equal(binding.Fingerprint, retained.Fingerprint);
  }

  [Fact]
  public void InvalidBackendCannotBeBound() {
    using var database = new TemporaryDatabase();
    using UrdStore store = UrdStore.Open(database.Path);
    Assert.Throws<ArgumentException>(() => store.ProfileSecrets.BindKey(Binding() with { Backend = (ProfileKeyBackend)999 }));
    Assert.Null(store.ProfileSecrets.ReadKeyBinding());
  }

  [Fact]
  public void InvalidStoredBackendIsConstrainedAndRejectedOnRead() {
    using var database = new TemporaryDatabase();
    using UrdStore store = UrdStore.Open(database.Path);
    store.ProfileSecrets.BindKey(Binding());
    Assert.Throws<SqliteException>(() => database.Execute("UPDATE profile_key_binding SET backend = 'invalid';"));
    database.Execute("PRAGMA ignore_check_constraints = ON; UPDATE profile_key_binding SET backend = 'invalid';");
    Assert.Equal(ProfileSecretFailure.InvalidData,
        Assert.Throws<ProfileSecretException>(() => store.ProfileSecrets.ReadKeyBinding()).Failure);
  }

  [Fact]
  public void LegacyMigrationRollsBackAllRowsAndCanReopenAfterRetry() {
    using var database = new TemporaryDatabase();
    ProviderConnection first = Connection(AuthenticationMethod.ApiKey), second = Connection(AuthenticationMethod.ApiKey);
    var registration = new ProviderRegistration("synthetic-client", "synthetic-subject", "account@example.invalid");
    var catalog = new ProviderModelCatalog(first.Id, null, [new("model", "Model")]);
    ProfileKeyBinding binding = Binding();
    using var protector = new ProfileSecretProtector(binding.ProfileId, new byte[32]);
    using (UrdStore store = UrdStore.Open(database.Path)) {
      store.Providers.Add(first);
      store.Providers.Add(second);
      SeedLegacyCredentials(database, first.Id, LegacyJson);
      SeedLegacyCredentials(database, second.Id, "not-json");
      database.Execute($"""
          UPDATE provider_connections SET generation = 7, credential_version = 8,
            registration_json = '{JsonSerializer.Serialize(registration)}'
          WHERE connection_id = '{first.Id:D}';
          """);
      Assert.True(store.Providers.SaveCatalog(first.Id, 7, catalog));
      Assert.Equal(ProfileSecretFailure.MissingKey, Assert.Throws<ProfileSecretException>(() =>
          store.ProfileSecrets.MigrateProviderCredentials(protector)).Failure);
      Assert.False(store.ProfileSecrets.CookiesProtected());
      Assert.Equal(ProfileSecretFailure.MissingKey,
          Assert.Throws<ProfileSecretException>(store.ProfileSecrets.MarkCookiesProtected).Failure);
      store.ProfileSecrets.BindKey(binding);
      Assert.False(store.ProfileSecrets.CookiesProtected());
      Assert.Equal(ProfileSecretFailure.InvalidData, Assert.Throws<ProfileSecretException>(() =>
          store.ProfileSecrets.MigrateProviderCredentials(protector)).Failure);
      IReadOnlyList<StoredProviderRow> failed = StoredProviders.Read(database);
      Assert.Equal(new[] { LegacyJson, "not-json" }, failed.Select(row => row.Credentials));
      Assert.All(failed, row => Assert.Null(row.CredentialsProtected));
      SeedLegacyCredentials(database, second.Id, LegacyJson);
    }

    using (UrdStore bootstrap = UrdStore.Open(database.Path)) {
      ProfileKeyBinding retained = Assert.IsType<ProfileKeyBinding>(bootstrap.ProfileSecrets.ReadKeyBinding());
      Assert.Equal(binding.ProfileId, retained.ProfileId);
      Assert.Equal(binding.SlotId, retained.SlotId);
      Assert.Equal(binding.Fingerprint, retained.Fingerprint);
      bootstrap.ProfileSecrets.BindKey(retained);
      Assert.Throws<ProfileSecretException>(() => bootstrap.ProfileSecrets.BindKey(Binding()));
      bootstrap.ProfileSecrets.MigrateProviderCredentials(protector);
      Assert.True(bootstrap.ProfileSecrets.HasProtectedSecrets());
      bootstrap.ProfileSecrets.MarkCookiesProtected();
      bootstrap.ProfileSecrets.MarkCookiesProtected();
    }
    using UrdStore reopened = UrdStore.Open(database.Path, protector);
    Assert.True(reopened.ProfileSecrets.CookiesProtected());
    ProviderState saved = reopened.Providers.Get(first.Id);
    Assert.Equal(7, saved.Generation);
    Assert.Equal(8, saved.CredentialVersion);
    Assert.Equal(registration, saved.Registration);
    Assert.Equal("model", Assert.Single(saved.Catalog!.Models).Id);
    Assert.Equal("synthetic-legacy", saved.Credentials?.ApiKey);
    Assert.Null(saved.CredentialsFailure);
    Assert.All(StoredProviders.Read(database), row => {
      Assert.Null(row.Credentials);
      Assert.NotEmpty(row.CredentialsProtected!);
    });
  }

  [Theory]
  [InlineData(false, ProfileSecretFailure.Unavailable)]
  [InlineData(true, ProfileSecretFailure.InvalidData)]
  public async Task UnreadableCredentialsRemainManagedButNotAvailable(bool wrongKey, ProfileSecretFailure expected) {
    using var database = new TemporaryDatabase();
    ProviderConnection authenticated = Connection(AuthenticationMethod.ApiKey), anonymous = Connection(AuthenticationMethod.None);
    using (UrdStore store = TestProfileSecrets.Open(database.Path)) {
      store.Providers.Add(authenticated);
      store.Providers.Add(anonymous);
      var saved = store.Providers.SetCredentials(authenticated.Id, 0, null, new("synthetic-key", null, null, null, null, []));
      Assert.True(store.Providers.SaveCatalog(authenticated.Id, saved.Generation,
          new(authenticated.Id, null, [new("model", "Model")])));
      Assert.True(store.ProfileSecrets.HasProtectedSecrets());
      Assert.Equal(ProfileSecretFailure.MissingKey, Assert.Throws<ProfileSecretException>(() =>
          store.ProfileSecrets.BindKey(Binding())).Failure);
    }

    using var mismatched = new ProfileSecretProtector(Guid.NewGuid(), new byte[32]);
    using UrdStore reopened = wrongKey ? UrdStore.Open(database.Path, mismatched) : UrdStore.Open(database.Path);
    var handler = new ScriptedOpenAIHandler("");
    var manager = new ProviderManager(reopened, () => new Uri("https://callback.example.invalid/"), handler);
    try {
      Assert.Equal(expected, reopened.Providers.Get(authenticated.Id).CredentialsFailure);
      Assert.Equal(2, (await manager.ListAsync()).Count);
      Assert.Equal(anonymous, Assert.Single(await manager.ListAvailableAsync()));
      var status = await manager.GetCredentialStatusAsync(authenticated.Id);
      Assert.True(status.HasCredentials);
      Assert.True(status.CredentialsUnavailable);
      Assert.False(status.RequiresSignIn);
      Assert.False((await manager.GetCredentialStatusAsync(anonymous.Id)).CredentialsUnavailable);
      Assert.Single((await manager.GetModelCatalogAsync(authenticated.Id)).Models);
      Assert.Equal("Renamed", (await manager.RenameAsync(authenticated.Id, "Renamed")).Name);
      var rejected = await Assert.ThrowsAsync<ProviderOperationException>(() => manager.SetApiKeyAsync(authenticated, "replacement"));
      Assert.Equal(ProviderFailure.CredentialsUnavailable, rejected.Failure);
      Assert.Empty(handler.Requests);
    } finally {
      await manager.ShutdownAsync();
      manager.Dispose();
    }
    using UrdStore recovered = TestProfileSecrets.Open(database.Path);
    Assert.Equal("synthetic-key", recovered.Providers.Get(authenticated.Id).Credentials?.ApiKey);
  }

  [Fact]
  public void UnlockDuringReadDoesNotTreatStoredCredentialsAsAbsentOrAllowClearingThem() {
    using var database = new TemporaryDatabase();
    ProviderConnection connection = Connection(AuthenticationMethod.ApiKey);
    using (UrdStore store = TestProfileSecrets.Open(database.Path)) {
      store.Providers.Add(connection);
      store.Providers.SetCredentials(connection.Id, 0, null, new("synthetic-key", null, null, null, null, []));
    }
    using (UrdStore store = UrdStore.Open(database.Path, new UnlockingProtector(1))) {
      ProviderState state = store.Providers.Get(connection.Id);
      Assert.True(state.HasSavedCredentials);
      Assert.Equal(ProfileSecretFailure.Unavailable, state.CredentialsFailure);
    }
    using (UrdStore store = UrdStore.Open(database.Path, new UnlockingProtector(2))) {
      var settings = new CustomProviderSettings(connection.Name, connection.Api, connection.Endpoint, AuthenticationMethod.None);
      var rejected = Assert.Throws<ProfileSecretException>(() => store.Providers.UpdateCustom(connection.Id, settings));
      Assert.Equal(ProfileSecretFailure.Unavailable, rejected.Failure);
      Assert.True(store.Providers.Get(connection.Id).HasSavedCredentials);
      Assert.Equal(connection, store.Providers.GetMetadata(connection.Id).Connection);
    }
  }

  [Theory]
  [InlineData("urd-secret-v1:invalid", false)]
  [InlineData("CfDJ8malformed", true)]
  [InlineData("unknown", false)]
  public void UnboundMcpSecretsPreventNewBinding(string value, bool oauthTokens) {
    using var database = new TemporaryDatabase();
    using UrdStore store = UrdStore.Open(database.Path);
    SeedMcpSecret(database, value, oauthTokens);
    Assert.True(store.ProfileSecrets.HasProtectedSecrets());
    Assert.Equal(ProfileSecretFailure.MissingKey, Assert.Throws<ProfileSecretException>(() => store.ProfileSecrets.BindKey(Binding())).Failure);
    Assert.Null(store.ProfileSecrets.ReadKeyBinding());
  }

  [Fact]
  public void LegacyMcpDataProtectionEnvelopeDoesNotPreventBinding() {
    using var database = new TemporaryDatabase();
    using UrdStore store = UrdStore.Open(database.Path);
    string legacy = new EphemeralDataProtectionProvider().CreateProtector("Urd.McpSecretProtection.v1").Protect("synthetic-token");
    SeedMcpSecret(database, legacy, oauthTokens: false);
    Assert.False(store.ProfileSecrets.HasProtectedSecrets());
    store.ProfileSecrets.BindKey(Binding());
    Assert.NotNull(store.ProfileSecrets.ReadKeyBinding());
  }

  private static void SeedMcpSecret(TemporaryDatabase database, string value, bool oauthTokens) {
    string auth = oauthTokens ? "automatic" : "bearerToken";
    string column = oauthTokens ? "oauth_tokens" : "credential";
    database.Execute($"""
        INSERT INTO mcp_servers (server_id, name, url, authentication, {column}, tools_json)
        VALUES ('{Guid.NewGuid():D}', 'Synthetic MCP', 'https://mcp.example.invalid', '{auth}', '{value}', '[]');
        """);
  }

  private static ProfileKeyBinding Binding() => new(Guid.NewGuid(), "synthetic-profile-slot", new byte[32]);

  private static ProviderConnection Connection(AuthenticationMethod method) => new(Guid.NewGuid(), "Synthetic",
      ProviderRoute.Custom, LlmApi.OpenAIResponses, new Uri("https://provider.example.invalid/"), method);

  private static void SeedLegacyCredentials(TemporaryDatabase database, Guid providerId, string json) => database.Execute($"""
      UPDATE provider_connections SET credentials_json = '{json}' WHERE connection_id = '{providerId:D}';
      """);

  private sealed class UnlockingProtector(int lockedReads) : IProfileSecretProtector {
    private int reads;
    public bool IsAvailable => Interlocked.Increment(ref reads) > lockedReads;
    public byte[] Protect(byte[] plaintext, string purpose) => TestProfileSecrets.Protector.Protect(plaintext, purpose);
    public byte[] Unprotect(byte[] ciphertext, string purpose) => TestProfileSecrets.Protector.Unprotect(ciphertext, purpose);
  }
}
