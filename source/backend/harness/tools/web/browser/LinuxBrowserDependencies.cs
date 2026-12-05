using System.Text.RegularExpressions;

namespace Urd.Core.Tools;

internal static partial class LinuxBrowserDependencies {
  internal static string? MissingLibrary(string output) {
    Match match = MissingLibraryPattern().Match(output);
    return match.Success ? match.Groups[1].Value : null;
  }

  internal static string MissingLibraryDiagnostic(string library) =>
      $"missing system library {library}. Install the package that provides it for your distribution, then retry.";

  [GeneratedRegex(@"error while loading shared libraries: ([a-zA-Z0-9+._-]+\.so(?:\.[a-zA-Z0-9._-]+)?): cannot open shared object file")]
  private static partial Regex MissingLibraryPattern();
}
