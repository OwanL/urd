using LibGit2Sharp;

namespace ReleaseRepository;

internal static class Program {
  public static int Main(string[] args) {
    bool windows = args is [_, "--target", "win-x64"];
    bool unix = args is [_, "--target", "linux-x64" or "osx-arm64", "--executables", _];
    if (args.Length != 1 && !windows && !unix) {
      Console.Error.WriteLine("Usage: ReleaseRepository <capture> [--target win-x64 | --target <unix-rid> --executables <nul-delimited-paths>]");
      return 2;
    }
    try {
      var executables = unix ? File.ReadAllText(args[4]).Split('\0', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal) : null;
      ReleaseSeed.Create(new SourceCapture(args[0]), args.Length == 1 ? null : windows, executables);
      return 0;
    } catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or LibGit2SharpException) {
      Console.Error.WriteLine($"Cannot seed release repository: {exception.Message}");
      return 1;
    }
  }
}
