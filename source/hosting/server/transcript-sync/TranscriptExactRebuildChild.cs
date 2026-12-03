using System.IO.Pipes;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Urd.Core.MarkdownRendering;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Urd.Core.TranscriptProjection;

namespace Urd.Server;

// The one-shot child never opens UrdStore, starts a server, writes history,
// or opens the derived cache. SQLite snapshots last for individual reads only.
internal static class TranscriptExactRebuildChild {
  internal const string Argument = "--transcript-exact-rebuild-child";
  internal const int StaleExit = 30;
  internal const int BudgetExit = 31;
  internal const int FailureExit = 32;
  internal const int UnavailableExit = 33;

  internal static bool TryRun(string[] args, out int exitCode) {
    exitCode = FailureExit;
    if (args.Length == 0 || args[0] != Argument)
      return false;
    if (args is not [_, var pipeId] || !Guid.TryParseExact(pipeId, "N", out _))
      return true;
    if (!OperatingSystem.IsWindows() || !WindowsExactRebuildProcess.IsCurrentProcessBounded(
        TranscriptExactRebuildProcess.WorkingSetBytes, TranscriptExactRebuildProcess.CommitBytes)) {
      exitCode = UnavailableExit;
      return true;
    }
    try {
      using var pipe = new NamedPipeClientStream(".", TranscriptExactRebuildProcess.PipeName(pipeId),
          PipeDirection.InOut, PipeOptions.CurrentUserOnly);
      pipe.Connect(timeout: 10_000);
      exitCode = Run(pipe, pipe);
    } catch (Exception error) when (error is IOException or TimeoutException or UnauthorizedAccessException) {
      // Startup may lose the server or its private pipe before accepting work.
    }
    return true;
  }

  private static int Run(Stream stdin, Stream stdout) {
    try {
      var request = TranscriptExactRebuildWire.ReadRequest(stdin);
      if (request.Version != TranscriptExactRebuildWire.Version
          || request.Representation != TranscriptMarkdownFormatter.RepresentationVersion
          || !Path.IsPathFullyQualified(request.DatabasePath)
          || request.Extent.From.Message.MessageId != request.Identity.MessageId)
        return FailureExit;
      using var database = new Database(new SqliteConnection(new SqliteConnectionStringBuilder {
        DataSource = request.DatabasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 1
      }.ToString()));
      var content = new MessageContentReader(database);
      return Rebuild(request, content, stdout);
    } catch (OutOfMemoryException) {
      return BudgetExit;
    } catch (SqliteException error) when (error.SqliteErrorCode == 7) { // SQLITE_NOMEM
      return BudgetExit;
    } catch (Exception error) when (error is ArgumentException or IOException or InvalidDataException
        or InvalidOperationException or JsonException or MarkdownAncestryLimitException or OverflowException or SqliteException) {
      // Do not echo paths, exception details or private source onto child pipes.
      return FailureExit;
    }
  }

  private static int Rebuild(TranscriptExactRebuildRequest request, MessageContentReader content, Stream stdout) {
    var extent = request.Extent;
    if (!IsSourceCurrent(content, extent))
      return StaleExit;
    string text;
    try {
      text = TranscriptSourceAppend.ReadWhole(content, extent, CancellationToken.None);
    } catch (InvalidDataException) when (!IsSourceCurrent(content, extent)) {
      return StaleExit;
    }
    if (!IsSourceCurrent(content, extent))
      return StaleExit;
    bool localImages = extent.From.Message.Role == MessageRole.Assistant;
    foreach (var block in TranscriptMarkdownFormatter.FormatRebuild(text, request.Identity, localImages, CancellationToken.None))
      TranscriptExactRebuildWire.WriteBlock(stdout, TranscriptMarkdownFormatter.Encode(block));
    if (!IsSourceCurrent(content, extent))
      return StaleExit;
    TranscriptExactRebuildWire.WriteBlock(stdout, []);
    stdout.Flush();
    return 0;
  }

  private static bool IsSourceCurrent(MessageContentReader content, MessageContentExtent extent) {
    try {
      content.ValidateSourceExtent(extent);
      return true;
    } catch (Exception error) when (error is KeyNotFoundException or HistoryRevisionConflictException or InvalidOperationException) {
      return false;
    }
  }
}
