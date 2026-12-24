using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Urd.Core.Providers;
using Urd.Core.Security;

namespace Urd.Core.Storage;

public enum ProfileKeyBackend { Native, SystemdCredentialV1 }

public sealed record ProfileKeyBinding(Guid ProfileId, string SlotId, byte[] Fingerprint,
    ProfileKeyBackend Backend = ProfileKeyBackend.Native) {
  public override string ToString() => "[profile key binding]";
}

// Coordinates durable profile identity and the cutover from legacy provider credentials.
public sealed class ProfileSecretStorage {
  private const string McpSecretPrefix = "urd-secret-v1:";
  private const int FingerprintSize = 32;
  private readonly Database database;

  internal ProfileSecretStorage(Database database) => this.database = database;

  public ProfileKeyBinding? ReadKeyBinding() => database.Read(ReadKeyBinding);

  public bool HasProtectedSecrets() => database.Read(HasProtectedSecrets);

  public bool CookiesProtected() => database.Read(transaction => database.Scalar<bool>(transaction,
      "SELECT cookies_protected FROM profile_key_binding WHERE singleton = 1;"));

  // After validating the protected sidecar, commit the marker before allowing browser work.
  public void MarkCookiesProtected() => database.WriteDurably(transaction => {
    if (database.Execute(transaction,
        "UPDATE profile_key_binding SET cookies_protected = 1 WHERE singleton = 1;") != 1)
      throw new ProfileSecretException(ProfileSecretFailure.MissingKey);
    return true;
  });

  // The caller has already stored the external vault key and verified its readback.
  public void BindKey(ProfileKeyBinding binding) {
    ArgumentNullException.ThrowIfNull(binding);
    if (binding.ProfileId == Guid.Empty || string.IsNullOrWhiteSpace(binding.SlotId) ||
        binding.Fingerprint is not { Length: FingerprintSize })
      throw new ArgumentException("Invalid profile key binding.", nameof(binding));

    string backend = binding.Backend switch {
      ProfileKeyBackend.Native => "native",
      ProfileKeyBackend.SystemdCredentialV1 => "systemd-credential-v1",
      _ => throw new ArgumentException("Invalid profile key backend.", nameof(binding))
    };
    byte[] fingerprint = (byte[])binding.Fingerprint.Clone();
    database.WriteDurably(transaction => {
      if (ReadKeyBinding(transaction) is { } existing) {
        if (existing.ProfileId == binding.ProfileId && string.Equals(existing.SlotId, binding.SlotId, StringComparison.Ordinal)
            && existing.Backend == binding.Backend && CryptographicOperations.FixedTimeEquals(existing.Fingerprint, fingerprint))
          return false;
        throw new ProfileSecretException(ProfileSecretFailure.InvalidData);
      }
      if (HasProtectedSecrets(transaction))
        throw new ProfileSecretException(ProfileSecretFailure.MissingKey);

      if (database.Execute(transaction, """
          INSERT INTO profile_key_binding (singleton, profile_id, slot_id, fingerprint, backend)
          VALUES (1, $profile, $slot, $fingerprint, $backend);
          """, ("$profile", binding.ProfileId), ("$slot", binding.SlotId), ("$fingerprint", fingerprint),
          ("$backend", backend)) != 1)
        throw new ProfileSecretException(ProfileSecretFailure.InvalidData);
      return true;
    });
  }

  public void MigrateProviderCredentials(IProfileSecretProtector protector) {
    ArgumentNullException.ThrowIfNull(protector);
    RequireProtector(protector);
    database.Write(transaction => {
      if (ReadKeyBinding(transaction) is null)
        throw new ProfileSecretException(ProfileSecretFailure.MissingKey);

      // Materialize only row IDs so at most one legacy credential is read at a time.
      List<long> legacyRows = database.Query(transaction, """
          SELECT rowid FROM provider_connections WHERE credentials_json IS NOT NULL ORDER BY rowid;
          """, row => row.GetInt64(0));
      foreach (long rowId in legacyRows)
        MigrateProvider(transaction, protector, rowId);
      return legacyRows.Count;
    });
  }

  internal static void RequireProtector(IProfileSecretProtector protector) {
    if (!protector.IsAvailable)
      throw new ProfileSecretException(ProfileSecretFailure.Unavailable);
  }

  internal static string ProviderPurpose(Guid id) => $"provider:{id:D}:credentials";

  internal static ProviderCredentials ParseProviderCredentials(byte[] json) {
    try {
      if (JsonSerializer.Deserialize<ProviderCredentials>(json) is { Scopes: not null } credentials &&
          !Array.Exists(credentials.Scopes, scope => scope is null))
        return credentials;
    } catch (Exception failure) when (failure is JsonException or InvalidOperationException) {
      // Never propagate a parser error that may include private input.
    }
    throw new ProfileSecretException(ProfileSecretFailure.InvalidData);
  }

  private ProfileKeyBinding? ReadKeyBinding(SqliteTransaction transaction) => database.QuerySingleOrDefault(transaction,
      "SELECT profile_id, slot_id, fingerprint, backend FROM profile_key_binding WHERE singleton = 1;", row => {
        if (!Guid.TryParseExact(row.GetString(0), "D", out Guid id) || id == Guid.Empty ||
            string.IsNullOrWhiteSpace(row.GetString(1)) || row.GetValue(2) is not byte[] { Length: FingerprintSize } fingerprint)
          throw new ProfileSecretException(ProfileSecretFailure.InvalidData);
        ProfileKeyBackend backend = row.GetValue(3) switch {
          "native" => ProfileKeyBackend.Native,
          "systemd-credential-v1" => ProfileKeyBackend.SystemdCredentialV1,
          _ => throw new ProfileSecretException(ProfileSecretFailure.InvalidData)
        };
        return new ProfileKeyBinding(id, row.GetString(1), fingerprint, backend);
      });

  private bool HasProtectedSecrets(SqliteTransaction transaction) {
    if (database.Scalar<long>(transaction, """
        SELECT EXISTS(SELECT 1 FROM provider_connections WHERE credentials_protected IS NOT NULL)
            OR EXISTS(SELECT 1 FROM browser_logins)
            OR EXISTS(SELECT 1 FROM browser_sites);
        """) != 0)
      return true;

    using SqliteCommand command = database.Command(transaction, """
        SELECT credential FROM mcp_servers WHERE credential IS NOT NULL
        UNION ALL
        SELECT oauth_tokens FROM mcp_servers WHERE oauth_tokens IS NOT NULL;
        """);
    using SqliteDataReader reader = command.ExecuteReader();
    while (reader.Read()) {
      if (reader.GetValue(0) is not string value || value.StartsWith(McpSecretPrefix, StringComparison.Ordinal) ||
          !IsLegacyMcpEnvelope(value))
        return true;
    }
    return false;
  }

  private static bool IsLegacyMcpEnvelope(string value) {
    // The previous ASP.NET Data Protection codec used unpadded base64url and the default
    // AES-CBC/HMACSHA256 encryptor: magic (4), key id (16), modifier (16), IV (16),
    // at least one padded AES block (16), and HMAC (32). Only the legacy codec authenticates it.
    if (value.Length < 134 || !value.StartsWith("CfDJ8", StringComparison.Ordinal) ||
        value.Any(character => !(char.IsAsciiLetterOrDigit(character) || character is '-' or '_')) ||
        !Base64Url.IsValid(value, out int size) || size < 100 || (size - 84) % 16 != 0)
      return false;

    ReadOnlySpan<byte> magic = [0x09, 0xf0, 0xc9, 0xf0];
    Span<byte> header = stackalloc byte[6];
    return Base64Url.TryDecodeFromChars(value.AsSpan(0, 8), header, out _) && header[..magic.Length].SequenceEqual(magic);
  }

  private void MigrateProvider(SqliteTransaction transaction, IProfileSecretProtector protector, long rowId) {
    var (id, json) = database.QuerySingleOrDefault(transaction, """
        SELECT connection_id, CAST(credentials_json AS BLOB), credentials_protected IS NOT NULL
        FROM provider_connections WHERE rowid = $rowId;
        """, row => {
          if (row.GetBoolean(2) || !Guid.TryParseExact(row.GetString(0), "D", out Guid id) || id == Guid.Empty)
            throw new ProfileSecretException(ProfileSecretFailure.InvalidData);
          return (id, (byte[])row.GetValue(1));
        }, ("$rowId", rowId));
    try {
      ParseProviderCredentials(json);
      byte[] ciphertext = protector.Protect(json, ProviderPurpose(id));
      if (database.Execute(transaction, """
          UPDATE provider_connections SET credentials_protected = $ciphertext, credentials_json = NULL WHERE rowid = $rowId;
          """, ("$ciphertext", ciphertext), ("$rowId", rowId)) != 1)
        throw new ProfileSecretException(ProfileSecretFailure.InvalidData);
    } finally {
      CryptographicOperations.ZeroMemory(json);
    }
  }
}
