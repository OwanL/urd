using Urd.Core.Security;

namespace Urd.Core.Tools;

// Startup owns the one-way cutover; normal browser launches never accept plaintext.
public static class BrowserSessionSecrets {
  public static bool HasProtectedCookies(string dataRoot) =>
      SessionCookieFile.Read(SessionCookieFile.PathFor(dataRoot), protector: null, allowLegacy: true).Protected;

  // Call before durably marking the cutover, then publish the protector to browser callers.
  // On retry, authenticate and durably rewrite an already-protected file before marking.
  public static void ProtectCookies(string dataRoot, IProfileSecretProtector protector, bool allowLegacy) {
    if (!protector.IsAvailable)
      throw new ProfileSecretException(ProfileSecretFailure.Unavailable);
    string path = SessionCookieFile.PathFor(dataRoot);
    var (cookies, legacy, protectedFile) = SessionCookieFile.Read(path, protector, allowLegacy);
    if (legacy || (allowLegacy && protectedFile))
      SessionCookieFile.WriteProtected(path, cookies!, protector);
  }
}
