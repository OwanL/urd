using System.Runtime.Versioning;
using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;

namespace Urd.Server;

// Protects MCP credentials with a durable key ring bound to the current Windows user.
internal static class McpSecretProtection {
  private const string ApplicationName = "Urd.McpSecretProtection";
  private const string Purpose = "Urd.McpSecretProtection.v1";

  internal static IDataProtector Create(string dataRoot) {
    ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
    if (!Path.IsPathFullyQualified(dataRoot))
      throw new ArgumentException("Data root must be a fully qualified path.", nameof(dataRoot));
    if (!OperatingSystem.IsWindows())
      throw new McpCredentialsUnavailableException();

    string keyDirectory = Path.Combine(Path.GetFullPath(dataRoot), "mcp-secrets", "keys");
    Directory.CreateDirectory(keyDirectory);
    IDataProtector protector = CreateProvider(new DirectoryInfo(keyDirectory)).CreateProtector(Purpose);

    const string probe = "MCP secret protection availability check";
    if (protector.Unprotect(protector.Protect(probe)) != probe)
      throw new CryptographicException("MCP secret protection availability check failed.");
    return protector;
  }

  [SupportedOSPlatform("windows")]
  private static IDataProtectionProvider CreateProvider(DirectoryInfo keyDirectory) =>
      DataProtectionProvider.Create(keyDirectory,
          builder => builder.SetApplicationName(ApplicationName).ProtectKeysWithDpapi());
}
