using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Urd.Core.Security;
using Urd.Core.Tools;

namespace Urd.Core.Storage;

internal sealed class BrowserSiteStorage(Database database, IProfileSecretProtector protector) {
  private const string Purpose = "browser-sites:v1";

  internal IReadOnlyList<SavedSite> List() {
    ProfileSecretStorage.RequireProtector(protector);
    return database.Read(transaction => ReadSnapshot(transaction).Saved.AsReadOnly());
  }

  internal void Observe(string origin, Guid? request, SiteEvidence evidence, string? name) {
    ProfileSecretStorage.RequireProtector(protector);
    database.Write(transaction => {
      BrowserSites sites = ReadSnapshot(transaction);
      if (!sites.Observe(origin, request, evidence, name))
        return false;

      byte[] json = JsonSerializer.SerializeToUtf8Bytes(sites);
      byte[] encrypted;
      try {
        encrypted = protector.Protect(json, Purpose);
      } finally {
        CryptographicOperations.ZeroMemory(json);
      }
      database.Execute(transaction, """
          INSERT INTO browser_sites (singleton, sites_protected) VALUES (1, $encrypted)
          ON CONFLICT (singleton) DO UPDATE SET sites_protected = excluded.sites_protected;
          """, ("$encrypted", encrypted));
      return true;
    });
  }

  private BrowserSites ReadSnapshot(SqliteTransaction transaction) {
    byte[]? encrypted = database.QuerySingleOrDefault(transaction,
        "SELECT sites_protected FROM browser_sites WHERE singleton = 1;", row => (byte[])row.GetValue(0));
    if (encrypted is null)
      return new BrowserSites();

    byte[] json = protector.Unprotect(encrypted, Purpose);
    try {
      BrowserSites sites = JsonSerializer.Deserialize<BrowserSites>(json)
          ?? throw new ProfileSecretException(ProfileSecretFailure.InvalidData);
      if (!IsValid(sites))
        throw new ProfileSecretException(ProfileSecretFailure.InvalidData);
      return sites;
    } catch (Exception error) when (error is JsonException or ArgumentException) {
      throw new ProfileSecretException(ProfileSecretFailure.InvalidData);
    } finally {
      CryptographicOperations.ZeroMemory(json);
    }
  }

  private static bool IsValid(BrowserSites sites) =>
      sites.Saved is { Count: <= BrowserSites.Capacity } && sites.Saved.All(site => site is not null &&
          site.Origin is { Length: > 0 and <= 2048 } origin && BrowserLoginOrigin.FromUrl(origin) == origin &&
          site.Name == BrowserSites.AppName(site.Name)) &&
      sites.FirstVisits is { Count: <= BrowserSites.FirstVisitCapacity } && sites.FirstVisits.All(IsValidCandidate) &&
      sites.Returning is { Count: <= BrowserSites.Capacity } && sites.Returning.All(IsValidCandidate);

  private static bool IsValidCandidate(SiteCandidate? candidate) =>
      candidate is not null && candidate.Key is { Length: 64 } key && key.All(Uri.IsHexDigit) &&
      candidate.First != Guid.Empty && (candidate.Second is null || candidate.Second != Guid.Empty);
}
