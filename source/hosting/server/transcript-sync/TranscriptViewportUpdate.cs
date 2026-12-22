using System.Globalization;
using System.Text.Json.Serialization;
using Urd.Core.Sessions;
using Urd.Core.TranscriptProjection;

namespace Urd.Server;

// A replacement targets the receiver's exact previous board, not absolute history ranks.
internal sealed record TranscriptViewportUpdate(TranscriptBlockWindow Board, TranscriptViewportPart Window,
    TranscriptReplaceRange? ReplaceRange) {
  internal static TranscriptBlockVersion[] Versions(TranscriptBlockWindow window) =>
      window.Blocks.Select(Version).ToArray();

  private static TranscriptBlockVersion Version(TranscriptBlock block) {
    // Markdown stamps omit order and entry rank. The wire stamp is for the *entire* block body.
    string stamp = block.Markdown is { } markdown
        ? string.Create(CultureInfo.InvariantCulture,
            $"{block.Kind}:{block.EntryOrder}:{markdown.Order}:{markdown.Identity.EntryOrder}:{markdown.ContentStamp}")
        : string.Create(CultureInfo.InvariantCulture, $"{block.Kind}:{block.EntryOrder}");
    return new(block.Id, stamp);
  }

  internal static TranscriptViewportUpdate Snapshot(TranscriptBlockWindow window, TranscriptBlockVersion[] versions,
      TranscriptBlockVersion[]? known = null) => Build(window, versions, null, versions.Length, known);

  internal static TranscriptViewportUpdate Replace(TranscriptBlockWindow window, TranscriptBlockVersion[] versions,
      TranscriptBlockVersion[] previous, string[]? rowVersions = null, string[]? previousRows = null) {
    var (range, count) = Changes(versions, previous);
    var update = Build(window, versions, range, count, null);
    if (rowVersions is null || previousRows is null)
      return update;

    // Several blocks can share a row, and a row's mutable facts can change without a block edit.
    var (rowRange, rowCount) = Changes(rowVersions, previousRows);
    if (rowCount == window.Rows.Count)
      return update;
    var rows = window.Rows.Skip(rowRange.Start).Take(rowCount).ToArray();
    return update with { Window = update.Window with { Rows = rows, RowRange = rowRange } };
  }

  private static (TranscriptReplaceRange Range, int Count) Changes<T>(T[] current, T[] previous) where T : IEquatable<T> {
    int prefix = 0, suffix = 0;
    int common = Math.Min(previous.Length, current.Length);
    while (prefix < common && current[prefix].Equals(previous[prefix]))
      prefix++;
    while (suffix < common - prefix && current[^(suffix + 1)].Equals(previous[^(suffix + 1)]))
      suffix++;
    return (new(prefix, previous.Length - prefix - suffix), current.Length - prefix - suffix);
  }

  private static TranscriptViewportUpdate Build(TranscriptBlockWindow window, TranscriptBlockVersion[] versions,
      TranscriptReplaceRange? range, int count, TranscriptBlockVersion[]? available) {
    int start = range?.Start ?? 0;
    var reusable = available is { Length: > 0 } && count != 0 ? available.ToHashSet() : null;
    var blocks = new TranscriptBlockVersion[count];
    for (int offset = 0; offset < count; offset++) {
      int index = start + offset;
      var version = versions[index];
      var block = window.Blocks[index];
      blocks[offset] = reusable?.Contains(version) == true ? version :
          new TranscriptBlockBody(version.Id, version.ContentStamp, block.EntryOrder, block.Kind, block.Markdown);
    }
    return new(window, new(window.Projection.State, window.FormatterVersion, blocks, window.Rows,
        window.HasBefore, window.HasAfter, versions.Length, window.Projection.WorkVersion), range);
  }
}

[JsonDerivedType(typeof(TranscriptBlockBody))]
internal record TranscriptBlockVersion(string Id, string ContentStamp);

internal sealed record TranscriptBlockBody(string Id, string ContentStamp, long EntryOrder, TranscriptBlockKind Kind,
    TranscriptMarkdownBlock? Markdown) : TranscriptBlockVersion(Id, ContentStamp);

internal sealed record TranscriptReplaceRange(int Start, int DeleteCount);
internal sealed record TranscriptViewportPart(TranscriptPositionState State, int FormatterVersion,
    IReadOnlyList<TranscriptBlockVersion> Blocks, IReadOnlyList<TranscriptRowFacts> Rows,
    bool HasBefore, bool HasAfter, int BlockCount, long WorkVersion,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TranscriptReplaceRange? RowRange = null);
