using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Urd.Core.Providers;
using Urd.Core.Security;

namespace Urd.Core.Storage;

// Keeps configuration, private credentials and asynchronous-result fences in one transaction.
internal sealed class ProviderStorage(Database database, IProfileSecretProtector protector) {
  private const string Columns = """
    connection_id, name, route, api, endpoint, authentication, generation, credential_version,
    registration_json, disconnecting, catalog_json, credentials_json IS NOT NULL AS has_legacy_credentials,
    credentials_protected IS NOT NULL AS has_protected_credentials,
    CASE WHEN $includeCredentials AND authentication <> 0 AND credentials_json IS NULL
        THEN credentials_protected END AS protected_credentials
    """;

  internal IReadOnlyList<ProviderConnection> List() => database.Read(transaction => database.Query(transaction,
      "SELECT connection_id, name, route, api, endpoint, authentication FROM provider_connections ORDER BY rowid;",
      ReadConnection));

  internal ProviderState Get(Guid id) => database.Read(transaction => Require(transaction, id, includeCredentials: true));

  internal ProviderState GetMetadata(Guid id) => database.Read(transaction => Require(transaction, id));

  internal bool CredentialsUnavailable(SqliteTransaction transaction, Guid id) =>
      Read(transaction, id, includeCredentials: true)?.CredentialsFailure is not null;

  internal IReadOnlyList<ProviderState> ListWithCatalog(SqliteTransaction transaction) {
    bool includeCredentials = protector.IsAvailable;
    return database.Query(transaction,
        $"SELECT {Columns} FROM provider_connections WHERE catalog_json IS NOT NULL AND disconnecting = 0;",
        row => ReadState(row, includeCredentials, includeCredentials), ("$includeCredentials", includeCredentials));
  }

  internal ProviderState Add(ProviderConnection connection) {
    if (connection.Id == Guid.Empty)
      throw new ArgumentException("Connection ID cannot be empty.", nameof(connection));

    return database.Write(transaction => {
      database.Execute(transaction, """
        INSERT INTO provider_connections
            (connection_id, name, route, api, endpoint, authentication, generation, credential_version, disconnecting)
        VALUES ($id, $name, $route, $api, $endpoint, $authentication, 0, 0, 0);
        """, ("$id", connection.Id), ("$name", connection.Name), ("$route", (int)connection.Route),
          ("$api", (int)connection.Api), ("$endpoint", connection.Endpoint.AbsoluteUri),
          ("$authentication", (int)connection.Authentication));
      return Require(transaction, connection.Id);
    });
  }

  internal ProviderState Rename(Guid id, string name) => database.Write(transaction => {
    database.Execute(transaction, "UPDATE provider_connections SET name = $name WHERE connection_id = $id;",
        ("$id", id), ("$name", name));
    return Require(transaction, id);
  });

  internal ProviderState UpdateCustom(Guid id, CustomProviderSettings settings) {
    if (settings.Authentication is not (AuthenticationMethod.None or AuthenticationMethod.ApiKey))
      throw new ArgumentException("Custom connections support API keys or no authentication.", nameof(settings));

    return database.Write(transaction => {
      ProviderState state = Require(transaction, id);
      if (state.Connection.Route != ProviderRoute.Custom)
        throw new ArgumentException("Only custom connections can be updated.");

      ProviderConnection connection = state.Connection with {
        Name = settings.Name, Api = settings.Api, Endpoint = settings.Endpoint, Authentication = settings.Authentication
      };
      if (ProviderManager.SameBinding(state.Connection, connection)) {
        database.Execute(transaction, "UPDATE provider_connections SET name = $name WHERE connection_id = $id;",
            ("$id", id), ("$name", connection.Name));
        return state with { Connection = connection };
      }
      if (state.HasSavedCredentials)
        RequireWritableCredentials(Require(transaction, id, includeCredentials: true));

      database.Execute(transaction, """
          UPDATE provider_connections SET name = $name, api = $api, endpoint = $endpoint,
              authentication = $authentication, generation = generation + 1, credential_version = credential_version + 1,
              registration_json = NULL, credentials_json = NULL, credentials_protected = NULL,
              disconnecting = 0, catalog_json = NULL
          WHERE connection_id = $id;
          """, ("$id", id), ("$name", connection.Name), ("$api", (int)connection.Api),
          ("$endpoint", connection.Endpoint.AbsoluteUri), ("$authentication", (int)connection.Authentication));
      return Require(transaction, id);
    });
  }

  internal void Remove(Guid id) => database.Write(transaction => {
    if (database.Execute(transaction,
        "DELETE FROM provider_connections WHERE connection_id = $id;", ("$id", id)) == 0)
      throw new KeyNotFoundException("Provider connection was not found.");
    return true;
  });

  internal string GetOrCreateHostId() => database.Write(transaction => {
    if (database.Scalar<string?>(transaction, "SELECT host_id FROM provider_host WHERE singleton = 1;") is string hostId)
      return hostId;

    hostId = $"urn:uuid:{Guid.NewGuid():D}";
    database.Execute(transaction,
        "INSERT INTO provider_host (singleton, host_id) VALUES (1, $host);", ("$host", hostId));
    return hostId;
  });

  internal ProviderState SetCredentials(Guid id, long expectedGeneration,
      ProviderRegistration? registration, ProviderCredentials credentials) => database.Write(transaction => {
    ProviderState state = RequireGeneration(transaction, id, expectedGeneration);
    if (state.Disconnecting)
      throw new ProviderOperationException(ProviderFailure.Disconnecting);
    RequireWritableCredentials(state);
    byte[] ciphertext = Protect(id, credentials);

    database.Execute(transaction, """
        UPDATE provider_connections SET generation = generation + 1, credential_version = credential_version + 1,
            registration_json = $registration, credentials_json = NULL, credentials_protected = $credentials,
            catalog_json = NULL
        WHERE connection_id = $id;
        """, ("$id", id), ("$registration", WriteJson(registration)), ("$credentials", ciphertext));
    return state with {
      Generation = checked(state.Generation + 1),
      CredentialVersion = checked(state.CredentialVersion + 1),
      Registration = registration,
      Credentials = credentials,
      HasSavedCredentials = true,
      Catalog = null
    };
  });

  internal bool SaveRefresh(Guid id, long expectedGeneration, long expectedCredentialVersion,
      ProviderCredentials credentials, bool clearCatalog = false) => database.Write(transaction => {
    ProviderState? state = Read(transaction, id, includeCredentials: true);
    if (state is null || state.Generation != expectedGeneration || state.CredentialVersion != expectedCredentialVersion)
      return false;
    RequireWritableCredentials(state);

    bool sameGrant = !clearCatalog && state.Credentials is { } previous
        && previous.RequiresSignIn == credentials.RequiresSignIn
        && previous.Scopes.ToHashSet(StringComparer.Ordinal).SetEquals(credentials.Scopes);
    database.Execute(transaction, """
        UPDATE provider_connections SET credential_version = credential_version + 1,
            credentials_json = NULL, credentials_protected = $credentials,
            catalog_json = CASE WHEN $sameGrant THEN catalog_json END
        WHERE connection_id = $id;
        """, ("$id", id), ("$credentials", Protect(id, credentials)), ("$sameGrant", sameGrant));
    return true;
  });

  // Do not change either version: an already-running refresh may still save its rotated token.
  internal void BeginDisconnect(Guid id) => database.Write(transaction => {
    ProviderState state = Require(transaction, id, includeCredentials: true);
    if (state.Connection.Authentication != AuthenticationMethod.None || state.HasSavedCredentials)
      RequireWritableCredentials(state);
    return database.Execute(transaction, "UPDATE provider_connections SET disconnecting = 1 WHERE connection_id = $id;",
        ("$id", id));
  });

  internal void CompleteDisconnect(Guid id, long expectedGeneration) => database.Write(transaction => {
    ProviderState state = RequireGeneration(transaction, id, expectedGeneration);
    if (!state.Disconnecting)
      throw new ProviderOperationException(ProviderFailure.ConnectionChanged);
    if (state.Connection.Authentication != AuthenticationMethod.None || state.HasSavedCredentials)
      RequireWritableCredentials(state);
    return database.Execute(transaction, """
        UPDATE provider_connections SET generation = generation + 1, credential_version = credential_version + 1,
            credentials_json = NULL, credentials_protected = NULL, catalog_json = NULL, disconnecting = 0
        WHERE connection_id = $id;
        """, ("$id", id));
  });

  internal bool SaveCatalog(Guid id, long expectedGeneration, ProviderModelCatalog catalog) {
    if (catalog.ConnectionId != id)
      throw new ArgumentException("Catalog belongs to a different connection.", nameof(catalog));

    return database.Write(transaction => database.Execute(transaction, """
        UPDATE provider_connections SET catalog_json = $catalog
        WHERE connection_id = $id AND generation = $generation AND disconnecting = 0;
        """, ("$id", id), ("$generation", expectedGeneration), ("$catalog", WriteJson(catalog))) != 0);
  }

  private ProviderState RequireGeneration(SqliteTransaction transaction, Guid id, long expectedGeneration) {
    ProviderState? state = Read(transaction, id, includeCredentials: true);
    if (state is null || state.Generation != expectedGeneration)
      throw new ProviderOperationException(ProviderFailure.ConnectionChanged);
    return state;
  }

  private ProviderState Require(SqliteTransaction transaction, Guid id, bool includeCredentials = false)
      => Read(transaction, id, includeCredentials) ?? throw new KeyNotFoundException("Provider connection was not found.");

  private ProviderState? Read(SqliteTransaction transaction, Guid id, bool includeCredentials) {
    // Use the same availability snapshot for the projection and its interpretation.
    bool protectionAvailable = protector.IsAvailable;
    bool readSecrets = includeCredentials && protectionAvailable;
    return database.QuerySingleOrDefault(transaction, $"SELECT {Columns} FROM provider_connections WHERE connection_id = $id;",
        row => ReadState(row, protectionAvailable, readSecrets), ("$id", id), ("$includeCredentials", readSecrets));
  }

  private ProviderState ReadState(SqliteDataReader row, bool protectionAvailable, bool readSecrets) {
    ProviderConnection connection = ReadConnection(row);
    bool legacy = row.Bool("has_legacy_credentials");
    bool saved = row.Bool("has_protected_credentials");
    var state = new ProviderState(connection, row.Long("generation"), row.Long("credential_version"),
        ReadJson<ProviderRegistration>(row, "registration_json"), null, row.Bool("disconnecting"),
        ReadJson<ProviderModelCatalog>(row, "catalog_json"), legacy || saved);
    if (legacy)
      return state with { CredentialsFailure = ProfileSecretFailure.InvalidData };
    if (connection.Authentication == AuthenticationMethod.None)
      return state;
    if (!protectionAvailable)
      return state with { CredentialsFailure = ProfileSecretFailure.Unavailable };
    if (!readSecrets || !saved)
      return state;

    try {
      return state with { Credentials = Unprotect(connection.Id, row.GetValue(row.GetOrdinal("protected_credentials"))) };
    } catch (ProfileSecretException failure) {
      return state with { CredentialsFailure = failure.Failure };
    }
  }

  private void RequireWritableCredentials(ProviderState state) {
    if (state.CredentialsFailure is { } failure)
      throw new ProfileSecretException(failure);
    ProfileSecretStorage.RequireProtector(protector);
  }

  private byte[] Protect(Guid id, ProviderCredentials credentials) {
    byte[] json = JsonSerializer.SerializeToUtf8Bytes(credentials);
    try {
      return protector.Protect(json, ProfileSecretStorage.ProviderPurpose(id));
    } finally {
      CryptographicOperations.ZeroMemory(json);
    }
  }

  private ProviderCredentials Unprotect(Guid id, object ciphertext) {
    if (ciphertext is not byte[] bytes)
      throw new ProfileSecretException(ProfileSecretFailure.InvalidData);
    byte[] json = protector.Unprotect(bytes, ProfileSecretStorage.ProviderPurpose(id));
    try {
      return ProfileSecretStorage.ParseProviderCredentials(json);
    } finally {
      CryptographicOperations.ZeroMemory(json);
    }
  }

  private static ProviderConnection ReadConnection(SqliteDataReader row) => new(row.Guid("connection_id"),
      row.String("name"), (ProviderRoute)row.Int("route"), (LlmApi)row.Int("api"),
      new Uri(row.String("endpoint"), UriKind.Absolute), (AuthenticationMethod)row.Int("authentication"));

  private static T? ReadJson<T>(SqliteDataReader row, string column) where T : class
      => row.NullableString(column) is string json ? JsonSerializer.Deserialize<T>(json) : null;

  private static string? WriteJson<T>(T? value) where T : class
      => value is null ? null : JsonSerializer.Serialize(value);
}
