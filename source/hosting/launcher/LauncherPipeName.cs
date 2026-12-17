using System.Security.Cryptography;
using System.Text;

namespace Urd.Launcher;

internal static class LauncherPipeName {
  internal const string Prefix = "urd-";

  internal static string ForProfile(string dataRoot) => Prefix + KeyForProfile(dataRoot);

  internal static string KeyForProfile(string dataRoot) {
    ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
    string profile = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataRoot));
    return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(profile.ToUpperInvariant())));
  }
}
