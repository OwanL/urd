using LibGit2Sharp;

namespace ReleaseRepository;

internal static class Program {
  public static int Main(string[] args) {
    if (args.Length != 1) {
      Console.Error.WriteLine("Usage: ReleaseRepository <fresh-source-only-capture>");
      return 2;
    }
    try {
      ReleaseSeed.Create(new SourceCapture(args[0]));
      return 0;
    } catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or LibGit2SharpException) {
      Console.Error.WriteLine($"Cannot seed release repository: {exception.Message}");
      return 1;
    }
  }
}
