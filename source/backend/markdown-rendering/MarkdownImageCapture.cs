using Microsoft.Extensions.AI;
using SkiaSharp;
using Urd.Core.Tools;

namespace Urd.Core.MarkdownRendering;

// Probe the format and dimensions of a bounded local file before exposing managed bytes.
internal static class MarkdownImageCapture {
  private const int MaxSourceBytes = 8 * 1024 * 1024;
  private const int MaxSide = 8192;
  private const long MaxPixels = 16_000_000;

  internal static (DataContent Image, int Width, int Height)? ForTranscript(string destination,
      string? workingDirectory) => Capture(destination, workingDirectory, false, MaxSourceBytes, CancellationToken.None);

  internal static (DataContent Image, int Width, int Height)? ForQuestion(string destination,
      string? workingDirectory, int remainingBytes, CancellationToken cancellation) =>
      Capture(destination, workingDirectory, true, Math.Min(remainingBytes, MaxSourceBytes), cancellation);

  private static (DataContent Image, int Width, int Height)? Capture(string destination,
      string? workingDirectory, bool restrictDirectory, int limit, CancellationToken cancellation) {
    try {
      cancellation.ThrowIfCancellationRequested();
      destination = ToolPaths.WindowsDrivePath(destination);
      if (!Path.IsPathFullyQualified(destination) && (workingDirectory is null || Path.IsPathRooted(destination)))
        return null;
      string path = ToolPaths.ResolveLexically(destination, workingDirectory ?? Path.GetPathRoot(destination)!);
      if (!IsLocal(path))
        return null;
      string? root = null;
      if (restrictDirectory) {
        root = QuestionRoot(path, workingDirectory, Path.IsPathFullyQualified(destination));
        if (root is null)
          return null;
      }
      path = ToolPaths.ResolveLinks(path);
      if (!IsLocal(path) || (root is not null && !Within(path, root)))
        return null;
      long length = new FileInfo(path).Length;
      if (length <= 0 || length > limit)
        return null;

      using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
          8192, FileOptions.SequentialScan);
      if (OpenedFilePath.Resolve(input.SafeFileHandle) is not { } opened || !IsLocal(opened)
          || (root is not null && !Within(opened, root)) || input.Length != length)
        return null;
      var bytes = new byte[(int)length];
      input.ReadExactly(bytes);
      if (input.ReadByte() != -1)
        return null;
      cancellation.ThrowIfCancellationRequested();
      using var data = SKData.CreateCopy(bytes);
      using var codec = SKCodec.Create(data);
      if (codec is null || codec.Info.Width is <= 0 or > MaxSide || codec.Info.Height is <= 0 or > MaxSide
          || (long)codec.Info.Width * codec.Info.Height > MaxPixels)
        return null;
      string? mime = codec.EncodedFormat switch {
        SKEncodedImageFormat.Png => "image/png",
        SKEncodedImageFormat.Jpeg => "image/jpeg",
        SKEncodedImageFormat.Webp => "image/webp",
        SKEncodedImageFormat.Gif => "image/gif",
        _ => null
      };
      return mime is null ? null : (new DataContent(bytes, mime), codec.Info.Width, codec.Info.Height);
    } catch (Exception failure) when (UnavailableFile(failure)) {
      return null;
    }
  }

  // Relative references must stay in the workspace, even if it is itself a temporary directory.
  private static string? QuestionRoot(string path, string? workingDirectory, bool absolute) {
    if (workingDirectory is not null && Within(path, workingDirectory))
      return ToolPaths.Resolve(workingDirectory, workingDirectory);
    if (!absolute)
      return null;

    // Accept either spelling of TMPDIR, but always contain the opened file within its physical root.
    string temporary = ToolPaths.TempDirectory;
    if (!IsLocal(temporary) || temporary == Path.GetPathRoot(temporary))
      return null;
    string resolved = ToolPaths.ResolveLinks(temporary);
    if (!IsLocal(resolved) || resolved == Path.GetPathRoot(resolved))
      return null;
    return Within(path, temporary) || Within(path, resolved) ? resolved : null;
  }

  private static bool Within(string path, string directory) {
    string relative = Path.GetRelativePath(directory, path);
    return !Path.IsPathRooted(relative) && relative != ".."
        && !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal);
  }

  private static bool IsLocal(string path) => !OperatingSystem.IsWindows()
      || (!path.StartsWith("\\\\", StringComparison.Ordinal) && new DriveInfo(Path.GetPathRoot(path)!).DriveType != DriveType.Network);

  internal static bool UnavailableFile(Exception failure) => failure is IOException or InvalidDataException
      or UnauthorizedAccessException or ArgumentException or NotSupportedException or DllNotFoundException or EntryPointNotFoundException
      or TypeInitializationException;
}
