using System.Text;
using System.Text.Json;

namespace Urd.Core.Tools;

// Applies exact replacements against one snapshot, preserving untouched bytes and line endings.
internal static class FileEdits {
  private static readonly UTF8Encoding utf8 = new(false, true);

  internal static Task ApplyAsync(string path, JsonElement edits, CancellationToken cancellation) =>
    AtomicFileSave.SaveAsync(path, create: false, (source, stage, token) => PrepareAsync(source!, stage, edits, token), cancellation);

  private static async Task PrepareAsync(Stream source, Stream stage, JsonElement edits, CancellationToken cancellation) {
    long length = source.Length;
    if (length > Array.MaxLength)
      throw new IOException("The file is too large to edit.");
    using var original = new MemoryStream((int)length);
    await source.CopyToAsync(original, cancellation).ConfigureAwait(false);
    string text = utf8.GetString(original.GetBuffer().AsSpan(0, (int)original.Length));
    cancellation.ThrowIfCancellationRequested();
    byte[] changed = ApplyReplacements(text, FindReplacements(text, edits, cancellation));
    await stage.WriteAsync(changed, cancellation).ConfigureAwait(false);
  }

  private static List<Replacement> FindReplacements(string original, JsonElement edits, CancellationToken cancellation) {
    int bomLength = original.StartsWith('\uFEFF') ? 1 : 0;
    string snapshot = original.Replace("\r\n", "\n", StringComparison.Ordinal);
    int[] crlfs = CrLfOffsets(original, original.Length - snapshot.Length);
    int count = edits.GetArrayLength();
    var replacements = new List<Replacement>(count);
    foreach (JsonElement edit in edits.EnumerateArray()) {
      cancellation.ThrowIfCancellationRequested();
      int number = replacements.Count + 1;
      try {
        replacements.Add(FindReplacement(edit, number));
      } catch (ArgumentException error) {
        string prefix = count > 1 ? $"Edit {number} of {count}: " : string.Empty;
        throw new ArgumentException($"{prefix}{error.Message} No changes were written.", error);
      }
    }
    replacements.Sort((left, right) => left.Start.CompareTo(right.Start));
    return replacements;

    Replacement FindReplacement(JsonElement edit, int number) {
      if (edit.ValueKind != JsonValueKind.Object)
        throw new ArgumentException("Expected an object.");
      string oldText = ToolArguments.RequireString(edit, "oldText");
      string newText = ToolArguments.RequireString(edit, "newText");
      oldText = oldText.Replace("\r\n", "\n", StringComparison.Ordinal);
      if (oldText.Length == 0)
        throw new ArgumentException("oldText must not be empty.");
      int start = snapshot.IndexOf(oldText, bomLength, StringComparison.Ordinal);
      if (start < 0)
        throw new ArgumentException("oldText was not found in the original file.");
      int second = snapshot.IndexOf(oldText, start + 1, StringComparison.Ordinal);
      if (second >= 0) {
        int firstLine = 1 + snapshot.AsSpan(0, start).Count('\n');
        int secondLine = firstLine + snapshot.AsSpan(start, second - start).Count('\n');
        string location = firstLine == secondLine ? $"both on line {firstLine}" : $"lines {firstLine} and {secondLine}";
        throw new ArgumentException($"oldText matches more than once (first matches: {location}). Include more surrounding text.");
      }
      int originalStart = OriginalOffset(crlfs, start);
      int originalEnd = OriginalOffset(crlfs, start + oldText.Length);
      string ending = LineEnding(original.AsSpan(originalStart, originalEnd - originalStart)) ?? LineEnding(original) ?? "\n";
      string replacement = newText.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", ending, StringComparison.Ordinal);
      return new Replacement(number, originalStart, originalEnd, replacement);
    }
  }

  // Only CRLF pairs shift positions. Record their offsets in the normalized snapshot.
  private static int[] CrLfOffsets(string original, int count) {
    if (count == 0)
      return [];
    var offsets = new int[count];
    int start = 0;
    for (int i = 0; i < count; i++) {
      int cr = original.IndexOf("\r\n", start, StringComparison.Ordinal);
      offsets[i] = cr - i;
      start = cr + 2;
    }
    return offsets;
  }

  private static int OriginalOffset(int[] crlfs, int offset) {
    // Count only pairs strictly before the boundary, so a newline match includes its CR.
    int index = Array.BinarySearch(crlfs, offset);
    return offset + (index >= 0 ? index : ~index);
  }

  private static byte[] ApplyReplacements(string original, List<Replacement> replacements) {
    var result = new StringBuilder(original.Length);
    int cursor = 0;
    int previousNumber = 0;
    foreach (Replacement replacement in replacements) {
      if (replacement.Start < cursor) {
        int first = Math.Min(previousNumber, replacement.Number);
        int second = Math.Max(previousNumber, replacement.Number);
        throw new ArgumentException($"Edits {first} and {second} overlap in the original file. Merge them into one edit. No changes were written.");
      }
      result.Append(original.AsSpan(cursor, replacement.Start - cursor));
      result.Append(replacement.Text);
      cursor = replacement.End;
      previousNumber = replacement.Number;
    }
    result.Append(original.AsSpan(cursor));
    return utf8.GetBytes(result.ToString());
  }

  private static string? LineEnding(ReadOnlySpan<char> text) {
    int newline = text.IndexOf('\n');
    if (newline < 0)
      return null;
    return newline > 0 && text[newline - 1] == '\r' ? "\r\n" : "\n";
  }

  // Submitted edit number and original UTF-16 boundaries survive sorting by file offset.
  private sealed record Replacement(int Number, int Start, int End, string Text);
}
