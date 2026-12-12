using System.Text;
using System.Text.Json;

namespace Urd.Core.Tools;

// Scans UTF-8 text while retaining only the current line and selected bounded page.
internal sealed class TextFilePage(string path, int offset, int limit, string continuationArgument) {
  private static readonly UTF8Encoding utf8 = new(false, true);
  private readonly char[] line = new char[ToolOutputLimits.MaxBytes + 1];
  private readonly List<string> output = [];
  private long lineNumber = 1;
  private int lineLength;
  private int outputBytes;
  private string? cutoff;
  private bool oversized;
  private bool pagingNoticeOverflow;

  public static async Task<ToolOutput> ReadAsync(Stream stream, string path, int offset, int limit,
      CancellationToken cancellation, string continuationArgument = "offset") {
    using var reader = new StreamReader(stream, utf8, detectEncodingFromByteOrderMarks: false, bufferSize: 8192, leaveOpen: true);
    var page = new TextFilePage(path, offset, limit, continuationArgument);
    char[] buffer = new char[8192];
    int count;
    while ((count = await reader.ReadAsync(buffer, cancellation).ConfigureAwait(false)) != 0) {
      cancellation.ThrowIfCancellationRequested();
      for (int index = 0; index < count; index++)
        page.Add(buffer[index]);
    }
    cancellation.ThrowIfCancellationRequested();
    return page.Finish();
  }

  // A reader without a shell cannot continue inside a line or inspect binary files.
  internal static bool CanPage(ReadOnlySpan<char> content) {
    const int noticeBytes = 256; // Reserve space for the line range and continuation argument.
    foreach (char character in content)
      if (IsBinaryControl(character))
        return false;
    foreach (Range line in content.Split('\n'))
      if (Encoding.UTF8.GetByteCount(content[line]) > ToolOutputLimits.MaxBytes - noticeBytes)
        return false;
    return true;
  }

  private static bool IsBinaryControl(char character) =>
      char.IsControl(character) && character is not ('\t' or '\r' or '\n' or '\f' or '\v');

  private void Add(char character) {
    if (IsBinaryControl(character))
      throw new ArgumentException("File appears to be binary, not UTF-8 text. Use bash for binary inspection.");
    if (character == '\n') {
      CompleteLine(endOfFile: false);
      lineNumber++;
      lineLength = 0;
      return;
    }
    if (lineLength < line.Length)
      line[lineLength++] = character;
  }

  private ToolOutput Finish() {
    CompleteLine(endOfFile: true);
    if (offset > lineNumber)
      throw new ArgumentException($"Offset {offset} is beyond end of file ({lineNumber} lines total).");
    long nextOffset = (long)offset + output.Count;
    string text = BuildPageText(nextOffset);
    // Leave room for paging notices without dropping lines past the advertised next offset.
    while (!ToolOutputLimit.Fits(text) && output.Count > 0) {
      cutoff = Encoding.UTF8.GetByteCount(text) > ToolOutputLimits.MaxBytes ? "bytes" : "lines";
      output.RemoveAt(output.Count - 1);
      if (output.Count == 0) {
        oversized = true;
        pagingNoticeOverflow = true;
      }
      nextOffset = (long)offset + output.Count;
      text = BuildPageText(nextOffset);
    }
    return new ToolOutput(text, [], JsonSerializer.SerializeToElement(new {
      totalLines = lineNumber, outputLines = output.Count, nextOffset = oversized ? offset : nextOffset,
      truncated = cutoff is not null, truncatedBy = cutoff, firstLineExceedsLimit = oversized && !pagingNoticeOverflow,
      maxLines = ToolOutputLimits.MaxLines, maxBytes = ToolOutputLimits.MaxBytes
    }));
  }

  private string BuildPageText(long nextOffset) {
    if (oversized) {
      string bashPath = OperatingSystem.IsWindows() ? path.Replace('\\', '/') : path;
      string quotedPath = "'" + bashPath.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
      string reason = pagingNoticeOverflow ? "cannot fit with the paging notice" : "exceeds the 50KB limit";
      return $"[Line {offset} {reason}. Use bash: sed -n '{offset}p' -- {quotedPath} | head -c 51200]";
    }
    string text = string.Join("\n", output);
    if (cutoff is not null)
      return text + $"\n\n[Showing lines {offset}-{nextOffset - 1} of {lineNumber}{(cutoff == "bytes" ? " (50KB limit)" : "")}. Use {continuationArgument}={nextOffset} to continue.]";
    return nextOffset <= lineNumber
      ? text + $"\n\n[{lineNumber - nextOffset + 1} more lines in file. Use {continuationArgument}={nextOffset} to continue.]" : text;
  }

  private void CompleteLine(bool endOfFile) {
    if (lineNumber < offset || lineNumber - offset >= limit || cutoff is not null)
      return;
    // Pi counts split segments for offsets, but excludes a terminal empty one from the truncation line cap.
    if (output.Count >= ToolOutputLimits.MaxLines && !(endOfFile && lineLength == 0)) {
      cutoff = "lines";
      return;
    }
    // The capped prefix may end halfway through a surrogate pair; never encode it.
    string text = lineLength == line.Length ? "" : new(line, 0, lineLength);
    int bytes = utf8.GetByteCount(text);
    int separatorBytes = output.Count == 0 ? 0 : 1;
    if (lineLength == line.Length || outputBytes + separatorBytes + bytes > ToolOutputLimits.MaxBytes) {
      cutoff = "bytes";
      oversized = output.Count == 0;
      return;
    }
    output.Add(text);
    outputBytes += separatorBytes + bytes;
  }
}
