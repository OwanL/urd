using System.Text;

namespace Urd.Core.Tools;

// Limits model-facing text before pruning, retaining the original in a readable temp file.
internal static class ToolOutputLimit {
  internal static async Task<ToolOutput> ApplyAsync(ToolOutput output) {
    if (Fits(output.Text))
      return output;

    if (output.Spill is { } existing)
      return Truncate(output, existing.Path);

    string path = Path.Combine(Path.GetTempPath(), $"urd-tool-output-{Guid.NewGuid():N}.txt");
    using var spill = new SpillFile(path);
    await using (var writer = new StreamWriter(spill.Stream, new UTF8Encoding(false)))
      await writer.WriteAsync(output.Text).ConfigureAwait(false);
    ToolOutput result = Truncate(output, path);
    spill.Publish();
    return result;
  }

  // Applies the shared cap to a result whose complete text is already saved at path, so tools
  // that spill locally share one saved file and the same truncate shape as the shared path.
  internal static ToolOutput ReuseSpill(string path, ToolOutput output) =>
    Fits(output.Text) ? output : Truncate(output, path);

  private static ToolOutput Truncate(ToolOutput output, string path) {
    string notice = $"[Output truncated. Full output: {path}]\n";
    ToolOutputSpill? spill = output.Spill;
    string preview = spill?.PreviewEnd is int end ? output.Text[..end] : output.Text;
    string suffix = spill?.Suffix ?? "";
    int remainingBytes = ToolOutputLimits.MaxBytes - Encoding.UTF8.GetByteCount(notice);
    suffix = suffix[..PrefixLength(suffix, remainingBytes, ToolOutputLimits.MaxLines - 1)];
    int previewBytes = remainingBytes - Encoding.UTF8.GetByteCount(suffix);
    int previewLines = ToolOutputLimits.MaxLines - 1 - suffix.Count(character => character == '\n') - (suffix.Length == 0 ? 0 : 1);
    string selected = spill?.Tail == true
      ? preview[TailStart(preview, previewBytes, previewLines)..]
      : preview[..PrefixLength(preview, previewBytes, previewLines)];
    // Keep explicit bounds for shell previews: neither notice nor command output is a reliable delimiter.
    var saved = spill is { Tail: true }
        ? spill with { PreviewStart = notice.Length, PreviewEnd = notice.Length + selected.Length, Suffix = suffix }
        : new ToolOutputSpill(path);
    return output with { Text = notice + selected + suffix, Spill = saved };
  }

  internal static bool Fits(string text) =>
    text.Length <= ToolOutputLimits.MaxBytes && Encoding.UTF8.GetByteCount(text) <= ToolOutputLimits.MaxBytes &&
    text.AsSpan().Count('\n') + (text.Length != 0 && text[^1] != '\n' ? 1 : 0) <= ToolOutputLimits.MaxLines;

  // Count lines as nonempty split segments plus empty lines, excluding a terminal empty segment.
  private static int PrefixLength(string text, int maxBytes, int maxLines) {
    int bytes = 0;
    int lines = 0;
    bool lineStart = true;
    int index = 0;
    while (index < text.Length) {
      int width = char.IsHighSurrogate(text[index]) && index + 1 < text.Length && char.IsLowSurrogate(text[index + 1]) ? 2 : 1;
      int nextBytes = Encoding.UTF8.GetByteCount(text.AsSpan(index, width));
      if (bytes + nextBytes > maxBytes || (lineStart && lines >= maxLines))
        break;
      if (lineStart)
        lines++;
      lineStart = text[index] == '\n';
      bytes += nextBytes;
      index += width;
    }
    return index;
  }

  private static int TailStart(string text, int maxBytes, int maxLines) {
    int bytes = 0;
    int lines = text.Length > 0 && text[^1] != '\n' ? 1 : 0;
    int index = text.Length;
    while (index > 0) {
      int width = char.IsLowSurrogate(text[index - 1]) && index > 1 && char.IsHighSurrogate(text[index - 2]) ? 2 : 1;
      int nextBytes = Encoding.UTF8.GetByteCount(text.AsSpan(index - width, width));
      int nextLines = lines + (text[index - 1] == '\n' ? 1 : 0);
      if (bytes + nextBytes > maxBytes || nextLines > maxLines)
        break;
      bytes += nextBytes;
      lines = nextLines;
      index -= width;
    }
    // The notice can displace part of the first line (including the start of a path).
    // Keep a partial tail only when even the final line cannot fit on its own.
    if (index > 0 && text[index - 1] != '\n') {
      int newline = text.IndexOf('\n', index);
      if (newline >= 0 && newline < text.Length - 1)
        return newline + 1;
    }
    return index;
  }

}
