using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Urd.Core.Security;
using Urd.Core.Tools;

namespace Urd.Core.Storage;

internal sealed class BrowserLoginStorage(Database database, IProfileSecretProtector protector) : IBrowserLoginStore {
  public bool IsAvailable => protector.IsAvailable;

  // Focusing a form only needs a presence check, not decrypted credentials.
  public bool Contains(string origin) {
    byte[] hash = OriginHash(origin);
    return database.Read(transaction => database.Scalar<bool>(transaction,
        "SELECT EXISTS(SELECT 1 FROM browser_logins WHERE origin_hash = $hash);", ("$hash", hash)));
  }

  public BrowserLogin? Read(string origin) {
    byte[] hash = OriginHash(origin);
    byte[]? encrypted = database.Read(transaction => database.QuerySingleOrDefault(transaction,
        "SELECT credentials_protected FROM browser_logins WHERE origin_hash = $hash;",
        row => (byte[])row.GetValue(0), ("$hash", hash)));
    if (encrypted is null)
      return null;

    byte[] json = protector.Unprotect(encrypted, Purpose(hash));
    try {
      BrowserLogin login = JsonSerializer.Deserialize<BrowserLogin>(json)
          ?? throw new ProfileSecretException(ProfileSecretFailure.InvalidData);
      login.Validate();
      return login;
    } catch (Exception error) when (error is JsonException or ArgumentException) {
      throw new ProfileSecretException(ProfileSecretFailure.InvalidData);
    } finally {
      CryptographicOperations.ZeroMemory(json);
    }
  }

  public void Save(string origin, BrowserLogin login) {
    byte[] hash = OriginHash(origin);
    login.Validate();
    byte[] json = JsonSerializer.SerializeToUtf8Bytes(login);
    byte[] encrypted;
    try {
      encrypted = protector.Protect(json, Purpose(hash));
    } finally {
      CryptographicOperations.ZeroMemory(json);
    }
    database.Write(transaction => database.Execute(transaction, """
        INSERT INTO browser_logins (origin_hash, credentials_protected) VALUES ($hash, $encrypted)
        ON CONFLICT (origin_hash) DO UPDATE SET credentials_protected = excluded.credentials_protected;
        """, ("$hash", hash), ("$encrypted", encrypted)));
  }

  public bool Forget(string origin) {
    byte[] hash = OriginHash(origin);
    return database.Write(transaction => database.Execute(transaction,
        "DELETE FROM browser_logins WHERE origin_hash = $hash;", ("$hash", hash))) != 0;
  }

  private byte[] OriginHash(string origin) {
    ProfileSecretStorage.RequireProtector(protector);
    if (origin.Length > 2048 || BrowserLoginOrigin.FromUrl(origin) != origin)
      throw new ArgumentException("Browser login origin is invalid.", nameof(origin));
    return SHA256.HashData(Encoding.UTF8.GetBytes(origin));
  }

  // Authenticate the lookup key too: a credential copied to another site's row must not fill there.
  private static string Purpose(byte[] hash) => $"browser-login:v1:{Convert.ToHexString(hash)}";
}
