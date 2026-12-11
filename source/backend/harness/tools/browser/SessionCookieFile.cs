using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Security.AccessControl;
using System.Security.Principal;
using Urd.Core.Security;

namespace Urd.Core.Tools;

// The sidecar contains bearer credentials. Access is limited to the current user,
// but not to this process or protected against administrators.
internal static class SessionCookieFile {
  internal const string Prefix = "urd-secret-v1:";
  internal const string Purpose = "browser:session-cookies";
  internal static readonly int MaximumFileBytes = ((ProfileSecretProtector.MaximumCiphertextBytes + 2) / 3) * 4 + Prefix.Length;
  private static readonly JsonSerializerOptions CookieJson = new(JsonSerializerDefaults.Web);
  private static readonly UTF8Encoding Utf8 = new(false, true);

  internal static string PathFor(string dataRoot) => Path.Combine(Path.GetFullPath(dataRoot), "playwright-profile.cookies.json");

  // A missing file is the only empty state. Never include file contents or paths in errors.
  internal static (SessionCookie[]? Cookies, bool Legacy, bool Protected) Read(string path,
      IProfileSecretProtector? protector, bool allowLegacy = false) {
    string text;
    try {
      using var stream = OpenRead(path);
      if (stream.Length > MaximumFileBytes)
        throw new ProfileSecretException(ProfileSecretFailure.InvalidData);
      using var reader = new StreamReader(stream, Utf8, detectEncodingFromByteOrderMarks: false);
      text = reader.ReadToEnd();
    } catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) {
      return (null, false, false);
    } catch (DecoderFallbackException) {
      throw new ProfileSecretException(ProfileSecretFailure.InvalidData);
    } catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException) {
      throw new ProfileSecretException(ProfileSecretFailure.Unavailable);
    }
    if (text.StartsWith(Prefix, StringComparison.Ordinal)) {
      byte[] encrypted;
      try {
        encrypted = Convert.FromBase64String(text[Prefix.Length..]);
        if (encrypted.Length == 0)
          throw new FormatException();
      } catch (FormatException) {
        throw new ProfileSecretException(ProfileSecretFailure.InvalidData);
      }
      // Classification must never attempt to decrypt with a new or unavailable key.
      if (protector is null)
        return (null, false, true);
      byte[] plaintext = protector.Unprotect(encrypted, Purpose);
      try {
        return (Parse(Utf8.GetString(plaintext)), false, true);
      } catch (DecoderFallbackException) {
        throw new ProfileSecretException(ProfileSecretFailure.InvalidData);
      } finally {
        System.Security.Cryptography.CryptographicOperations.ZeroMemory(plaintext);
      }
    }
    if (!allowLegacy || Utf8.GetByteCount(text) > ProfileSecretProtector.MaximumPlaintextBytes)
      throw new ProfileSecretException(ProfileSecretFailure.InvalidData);
    return (Parse(text), true, false);
  }

  private static SessionCookie[] Parse(string text) {
    try {
      SessionCookie[]? cookies = JsonSerializer.Deserialize<SessionCookie[]>(text, CookieJson);
      if (cookies is null || cookies.Any(cookie => cookie is null || cookie.Name is null || cookie.Value is null ||
          cookie.Domain is null || cookie.Path is null || cookie.SameSite is null))
        throw new JsonException();
      return cookies;
    } catch (Exception error) when (error is JsonException or NotSupportedException) {
      throw new ProfileSecretException(ProfileSecretFailure.InvalidData);
    }
  }

  internal static void WriteProtected(string path, IEnumerable<SessionCookie> cookies, IProfileSecretProtector protector) {
    if (!protector.IsAvailable)
      throw new ProfileSecretException(ProfileSecretFailure.Unavailable);
    byte[] plaintext = JsonSerializer.SerializeToUtf8Bytes(cookies, CookieJson);
    try {
      if (plaintext.Length > ProfileSecretProtector.MaximumPlaintextBytes)
        throw new ProfileSecretException(ProfileSecretFailure.InvalidData);
      byte[] encrypted = protector.Protect(plaintext, Purpose);
      try {
        Write(path, Prefix + Convert.ToBase64String(encrypted));
      } catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException) {
        throw new ProfileSecretException(ProfileSecretFailure.Unavailable);
      }
    } finally {
      System.Security.Cryptography.CryptographicOperations.ZeroMemory(plaintext);
    }
  }

  private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;

  internal static FileStream OpenRead(string path) {
    DeleteLegacyStage(path);
    if (OperatingSystem.IsWindows()) {
      FileSecurity security = CurrentUserSecurity();
      FileStream stream = new FileInfo(path).Create(FileMode.Open,
          FileSystemRights.Read | FileSystemRights.ChangePermissions | FileSystemRights.Synchronize,
          FileShare.Read, 4096, FileOptions.None, security);
      try {
        stream.SetAccessControl(security);
        return stream;
      } catch {
        stream.Dispose();
        throw;
      }
    }
    var unixStream = File.OpenRead(path);
    try {
      File.SetUnixFileMode(unixStream.SafeFileHandle, OwnerOnly);
      return unixStream;
    } catch {
      unixStream.Dispose();
      throw;
    }
  }

  internal static void Write(string path, string contents) {
    // The profile directory must already exist; creating it here would require
    // durably syncing its own parent before the cookie cutover can be marked.
    DeleteLegacyStage(path);
    string staging = path + "." + Guid.NewGuid().ToString("N") + ".staging";
    bool created = false;
    try {
      using (var stream = CreateStage(staging)) {
        created = true;
        using (var writer = new StreamWriter(stream, leaveOpen: true)) {
          writer.Write(contents);
          writer.Flush();
        }
        stream.Flush(flushToDisk: true);
      }
      DurableCookieReplacement.Move(staging, path);
    } finally {
      if (created)
        DeleteStage(staging);
    }
  }

  private static FileStream CreateStage(string path) {
    if (OperatingSystem.IsWindows())
      return new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.Write | FileSystemRights.Synchronize,
          FileShare.None, 4096, FileOptions.None, CurrentUserSecurity());
    return new FileStream(path, new FileStreamOptions {
      Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = OwnerOnly
    });
  }

  [SupportedOSPlatform("windows")]
  private static FileSecurity CurrentUserSecurity() {
    using var identity = WindowsIdentity.GetCurrent();
    var user = identity.User ?? throw new InvalidOperationException("The current Windows user has no security identifier.");
    var security = new FileSecurity();
    security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
    security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, AccessControlType.Allow));
    return security;
  }

  private static void DeleteLegacyStage(string path) => DeleteStage(path + ".staging");

  private static void DeleteStage(string path) {
    try {
      File.Delete(path);
    } catch (Exception error) when (error is IOException or UnauthorizedAccessException) {
      // A stale stage is disposable; never read it or report its contents.
    }
  }
}

internal sealed record SessionCookie(string Name, string Value, string? Domain, string? Path, float Expires,
    bool HttpOnly, bool Secure, string SameSite, string? PartitionKey);
