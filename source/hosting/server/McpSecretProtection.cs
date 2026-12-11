using System.Runtime.Versioning;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Urd.Core.Security;
using Urd.Core.Storage;

namespace Urd.Server;

internal sealed class McpSecretProtection {
  private const string Prefix = "urd-secret-v1:";
  private const string ApplicationName = "Urd.McpSecretProtection";
  private const string LegacyPurpose = "Urd.McpSecretProtection.v1";
  private static readonly UTF8Encoding Utf8 = new(false, true);
  private readonly IProfileSecretProtector? profileSecrets;
  private readonly Lazy<IDataProtector>? legacy;
  private readonly bool allowed;

  internal McpSecretProtection(string dataRoot, IDataProtector? legacyProtector, IProfileSecretProtector? profileSecrets) {
    this.profileSecrets = profileSecrets;
    // The legacy protector is an explicit test seam; production never supplies one.
    allowed = OperatingSystem.IsWindows() || legacyProtector is not null;
    if (legacyProtector is not null)
      legacy = new(() => legacyProtector);
    else if (OperatingSystem.IsWindows())
      legacy = new(() => CreateLegacy(dataRoot));
  }

  internal bool IsAvailable {
    get {
      try { return allowed && profileSecrets?.IsAvailable == true; }
      catch (Exception) { return false; }
    }
  }

  internal string Protect(Guid id, string field, string value) {
    try {
      if (!IsAvailable) throw new McpCredentialsUnavailableException();
      return Prefix + Convert.ToBase64String(profileSecrets!.Protect(Utf8.GetBytes(value), Purpose(id, field)));
    } catch (McpCredentialsUnavailableException) { throw; }
    catch (Exception) { throw new McpCredentialsUnavailableException(); }
  }

  internal string Unprotect(Guid id, string field, string value) {
    try {
      if (!IsAvailable) throw new McpCredentialsUnavailableException();
      if (value.StartsWith(Prefix, StringComparison.Ordinal))
        return Utf8.GetString(profileSecrets!.Unprotect(Convert.FromBase64String(value[Prefix.Length..]), Purpose(id, field)));
      return legacy?.Value.Unprotect(value) ?? throw new McpCredentialsUnavailableException();
    } catch (McpCredentialsUnavailableException) { throw; }
    catch (Exception) { throw new McpCredentialsUnavailableException(); }
  }

  internal SavedMcpServer Rewrap(SavedMcpServer server) {
    if (!IsLegacy(server.Credential) && !IsLegacy(server.OAuthTokens))
      return server;
    // Verify both fields before writing either, including an already migrated field.
    string? credential = server.Credential is null ? null : Unprotect(server.Id, "credential", server.Credential);
    string? tokens = server.OAuthTokens is null ? null : Unprotect(server.Id, "oauth-tokens", server.OAuthTokens);
    return server with {
      Credential = IsLegacy(server.Credential) ? Protect(server.Id, "credential", credential!) : server.Credential,
      OAuthTokens = IsLegacy(server.OAuthTokens) ? Protect(server.Id, "oauth-tokens", tokens!) : server.OAuthTokens
    };
  }

  private static bool IsLegacy(string? value) => value is not null && !value.StartsWith(Prefix, StringComparison.Ordinal);

  private static string Purpose(Guid id, string field) => $"mcp:{id:D}:{field}";

  private static IDataProtector CreateLegacy(string dataRoot) {
    if (!OperatingSystem.IsWindows()) throw new McpCredentialsUnavailableException();
    ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
    if (!Path.IsPathFullyQualified(dataRoot))
      throw new ArgumentException("Data root must be a fully qualified path.", nameof(dataRoot));
    var directory = new DirectoryInfo(Path.Combine(Path.GetFullPath(dataRoot), "mcp-secrets", "keys"));
    if (!directory.Exists) throw new McpCredentialsUnavailableException();
    return CreateLegacyProvider(directory).CreateProtector(LegacyPurpose);
  }

  [SupportedOSPlatform("windows")]
  private static IDataProtectionProvider CreateLegacyProvider(DirectoryInfo directory) =>
      DataProtectionProvider.Create(directory, builder => builder.SetApplicationName(ApplicationName)
          .ProtectKeysWithDpapi().DisableAutomaticKeyGeneration());
}
