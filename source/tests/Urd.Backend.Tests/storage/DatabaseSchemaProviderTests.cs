using Urd.Backend.Tests.Support;
using Urd.Core.Preferences;
using Urd.Core.Storage;
using Xunit;

namespace Urd.Backend.Tests.Storage;

public sealed class DatabaseSchemaProviderTests {
  [Fact]
  public void McpServerStoragePersistsOpaqueProtectedPayloads() {
    using var database = new TemporaryDatabase();
    using UrdStore store = UrdStore.Open(database.Path);
    var bearer = new SavedMcpServer(Guid.NewGuid(), "Bearer", "https://bearer.example.invalid/mcp",
        "bearerToken", ["search"], null, "opaque-credential-ciphertext", null);
    var automatic = new SavedMcpServer(Guid.NewGuid(), "Automatic", "https://automatic.example.invalid/mcp",
        "automatic", [], null, null, "opaque-oauth-ciphertext");

    Assert.True(store.McpServers.Save(bearer, existing: false));
    Assert.True(store.McpServers.Save(automatic, existing: false));
    Assert.False(store.McpServers.Save(bearer, existing: false));
    SavedMcpServer storedBearer = Assert.Single(store.McpServers.List(), server => server.Id == bearer.Id);
    Assert.Equal("opaque-credential-ciphertext", storedBearer.Credential);
    Assert.Equal(new[] { "search" }, storedBearer.Tools);
    Assert.Equal("opaque-oauth-ciphertext", store.McpServers.Find(automatic.Id)!.OAuthTokens);

    SavedMcpServer updated = bearer with { Name = "Renamed", Tools = ["search", "read"] };
    Assert.True(store.McpServers.Save(updated, existing: true));
    Assert.False(store.McpServers.Save(updated with { Id = Guid.NewGuid() }, existing: true));
    Assert.Equal("Renamed", store.McpServers.Find(bearer.Id)!.Name);
    Assert.True(store.McpServers.Remove(bearer.Id));
    Assert.False(store.McpServers.Remove(bearer.Id));
  }

  [Fact]
  public void Schema41UpgradeRecoversFromFailureAndPreservesData() {
    using var database = new TemporaryDatabase();
    Guid session = database.SeedPrimary();
    database.RecreateSchema(41, "CREATE VIEW mcp_servers AS SELECT 'preserved' AS value;");

    database.AssertMigrationFails(41, "mcp_servers");
    Assert.Equal("preserved", database.Scalar("SELECT value FROM mcp_servers;")); // raw-sql: failed upgrade preserves the conflicting object
    Assert.Equal(1L, database.Scalar($"SELECT COUNT(*) FROM sessions WHERE session_id = '{session:D}';")); // raw-sql: failed upgrade preserves application data
    database.Execute("DROP VIEW mcp_servers;");

    using UrdStore upgraded = database.OpenCurrent();
    Assert.Equal("table", database.SchemaObjectType("mcp_servers"));
    Assert.Equal(1L, database.Scalar($"SELECT COUNT(*) FROM sessions WHERE session_id = '{session:D}';")); // raw-sql: upgrade preserves application data
  }

  [Fact]
  public void FreshProviderSchemaEnforcesRouteAndApiConstraints() {
    using var database = new TemporaryDatabase();
    database.Seed();
    AssertRouteAndApiConstraints(database);
  }

  private static void AssertRouteAndApiConstraints(TemporaryDatabase database) {
    database.Execute("""
      INSERT INTO provider_connections
          (connection_id, name, route, api, endpoint, authentication, generation, credential_version, disconnecting)
      VALUES ('copilot', 'Copilot', 3, 0, 'https://example.invalid', 0, 0, 0, 0);
      """); // raw-sql: route 3 is accepted on fresh and upgraded databases
    database.AssertConstraintsReject(
        "UPDATE provider_connections SET route = 4 WHERE connection_id = 'copilot';",
        "UPDATE provider_connections SET api = 2 WHERE connection_id = 'copilot';");
    database.Execute("UPDATE provider_connections SET api = 1 WHERE connection_id = 'copilot';");
    Assert.Equal(1L, database.Scalar("SELECT api FROM provider_connections WHERE connection_id = 'copilot';")); // raw-sql: verify the existing API constraint is unchanged
  }

  [Fact]
  public void Schema46UpgradePreservesProviderDataAndRecoversFromFailure() {
    using var database = new TemporaryDatabase();
    database.Seed();
    database.RecreateSchema(46, """
      INSERT INTO provider_connections VALUES
          ('connection', 'Provider', 2, 1, 'https://example.invalid', 1, 7, 8,
           'registration', 'credentials', 1, 'catalog');
      INSERT INTO model_settings VALUES ('connection', 'model', 3, 1, 12345);
      CREATE VIEW next_model_settings AS SELECT 'preserved' AS value;
      """); // raw-sql: seed every connection field and a dependent model, then fail after the copy begins

    database.AssertMigrationFails(46, "next_model_settings");
    Assert.Equal("preserved", database.Scalar("SELECT value FROM next_model_settings;")); // raw-sql: the preexisting obstruction survives rollback
    Assert.Null(database.SchemaObjectType("next_provider_connections"));
    Assert.Equal(1L, database.Scalar("SELECT COUNT(*) FROM model_settings WHERE connection_id = 'connection' AND model_id = 'model';")); // raw-sql: a failed migration retains the seeded model row
    database.Execute("DROP VIEW next_model_settings;");

    using UrdStore upgraded = database.OpenCurrent();
    const string retainedConnection = """
        SELECT COUNT(*) FROM provider_connections WHERE connection_id = 'connection' AND name = 'Provider'
            AND route = 2 AND api = 1 AND endpoint = 'https://example.invalid' AND authentication = 1
            AND generation = 7 AND credential_version = 8 AND registration_json = 'registration'
            AND credentials_json = 'credentials' AND disconnecting = 1 AND catalog_json = 'catalog';
        """;
    Assert.Equal(1L, database.Scalar(retainedConnection)); // raw-sql: compare every column of the deliberately opaque migration fixture
    Assert.Equal(1L, database.Scalar("SELECT COUNT(*) FROM model_settings WHERE connection_id = 'connection' AND model_id = 'model' AND family = 3 AND supports_images = 1 AND context_window = 12345;")); // raw-sql: migration retains the dependent row and its values
    Assert.Equal(1L, database.Scalar("SELECT COUNT(*) FROM pragma_foreign_key_list('model_settings') WHERE \"from\" = 'connection_id' AND \"table\" = 'provider_connections' AND \"to\" = 'connection_id' AND on_delete = 'CASCADE';")); // raw-sql: SQLite must bind the foreign key to the renamed table
    database.AssertForeignKeysValid();
    database.AssertConstraintsReject("""
      PRAGMA foreign_keys = ON;
      INSERT INTO model_settings (connection_id, model_id, family, supports_images)
      VALUES ('missing', 'model', 0, 0);
      """);
    database.Execute("PRAGMA foreign_keys = ON; DELETE FROM provider_connections WHERE connection_id = 'connection';");
    Assert.Equal(0L, database.Scalar("SELECT COUNT(*) FROM model_settings;")); // raw-sql: migrated foreign key still cascades deletion
    AssertRouteAndApiConstraints(database);
  }

  [Fact]
  public void Schema48ModelFamilyMigrationPreservesOverridesAndRecoversFromFailure() {
    using var database = new TemporaryDatabase();
    database.Seed();
    database.RecreateSchema(48, """
      INSERT INTO provider_connections
          (connection_id, name, route, api, endpoint, authentication, generation, credential_version, disconnecting)
      VALUES ('provider', 'Provider', 2, 0, 'https://example.invalid', 0, 0, 0, 0);
      INSERT INTO model_settings
          (connection_id, model_id, family, supports_images, context_window)
      VALUES ('provider', 'model', 3, 0, NULL);
      ALTER TABLE model_settings ADD COLUMN family_explicit TEXT;
      """);

    database.AssertMigrationFails(48, "family_explicit");
    database.AssertColumn("model_settings", "family_explicit", "TEXT", required: false);
    Assert.Equal(1L, database.Scalar("SELECT COUNT(*) FROM model_settings WHERE model_id = 'model' AND family = 3;")); // raw-sql: failure preserves the explicit family
    database.Execute("ALTER TABLE model_settings DROP COLUMN family_explicit;");

    using UrdStore upgraded = database.OpenCurrent();
    Assert.Equal(1L, database.Scalar("SELECT family_explicit FROM model_settings WHERE model_id = 'model';")); // raw-sql: existing settings remain explicit
  }

  [Fact]
  public void Schema62UpgradePreservesSavedReasoningChoices() {
    using var database = new TemporaryDatabase();
    Guid session;
    var selection = TestLlmSelection.Default with { ReasoningEffort = "extraHigh" };
    var model = new ConfiguredModel(selection.Connection.Id, selection.ModelId, selection.ReasoningEffort);
    using (UrdStore store = UrdStore.Open(database.Path)) {
      new PreferenceManager(store).SetBucketModels(ModelBucket.Small, [model]);
      session = store.SubmitPrompt(selection: selection).SessionId;
    }
    // Schema 62 lacks the usage rollups and doesn't recognize the new reasoning values.
    database.RecreateSchema(62);

    using UrdStore reopened = database.OpenCurrent();
    Assert.Equal(model, Assert.Single(new PreferenceManager(reopened).Read().ModelChoices.Small));
    Assert.Equal(selection, reopened.Executions.ReadLatestSelection(session));
  }
}
