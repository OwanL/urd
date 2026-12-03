using System.Globalization;
using System.Text.Json.Serialization;
using Urd.Core.Sessions;
using Urd.Core.TranscriptProjection;

namespace Urd.Server;

// A replacement targets the receiver's exact previous board, not absolute history ranks.
internal sealed record TranscriptViewportUpdate(TranscriptViewport Viewport, TranscriptViewportPart Window,
    TranscriptReplaceRange? ReplaceRange) {
  internal static TranscriptBlockVersion[] Versions(TranscriptViewport viewport) =>
      viewport.Window.Blocks.Select(Version).ToArray();

  private static TranscriptBlockVersion Version(TranscriptProjectedBlock block) {
    // Markdown stamps omit order and entry rank. The wire stamp is for the *entire* block body.
    string stamp = block.Markdown is { } markdown
        ? string.Create(CultureInfo.InvariantCulture,
            $"{block.Kind}:{block.EntryOrder}:{markdown.Order}:{markdown.Identity.EntryOrder}:{markdown.ContentStamp}")
        : string.Create(CultureInfo.InvariantCulture, $"{block.Kind}:{block.EntryOrder}");
    return new(block.Id, stamp);
  }

  internal static TranscriptViewportUpdate Snapshot(TranscriptViewport viewport, TranscriptBlockVersion[] versions,
      TranscriptBlockVersion[]? known = null) => Build(viewport, versions, null, versions.Length, known);

  internal static TranscriptViewportUpdate Replace(TranscriptViewport viewport, TranscriptBlockVersion[] versions,
      TranscriptBlockVersion[] previous, bool referencePrevious = true) {
    int prefix = 0, suffix = 0;
    int common = Math.Min(previous.Length, versions.Length);
    while (prefix < common && versions[prefix] == previous[prefix])
      prefix++;
    while (suffix < common - prefix && versions[^(suffix + 1)] == previous[^(suffix + 1)])
      suffix++;
    var range = new TranscriptReplaceRange(prefix, previous.Length - prefix - suffix);
    return Build(viewport, versions, range, versions.Length - prefix - suffix, referencePrevious ? previous : null);
  }

  private static TranscriptViewportUpdate Build(TranscriptViewport viewport, TranscriptBlockVersion[] versions,
      TranscriptReplaceRange? range, int count, TranscriptBlockVersion[]? available) {
    var window = viewport.Window;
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
    return new(viewport, new(window.Projection?.State ?? window.State, window.FormatterVersion, blocks, window.Rows,
        window.HasBefore, window.HasAfter, versions.Length, window.Projection?.WorkVersion), range);
  }
}

[JsonDerivedType(typeof(TranscriptBlockBody))]
internal record TranscriptBlockVersion(string Id, string ContentStamp);

internal sealed record TranscriptBlockBody(string Id, string ContentStamp, long EntryOrder, TranscriptProjectedKind Kind,
    TranscriptMarkdownBlock? Markdown) : TranscriptBlockVersion(Id, ContentStamp);

internal sealed record TranscriptReplaceRange(int Start, int DeleteCount);
internal sealed record TranscriptViewportPart(TranscriptPositionState State, int FormatterVersion,
    IReadOnlyList<TranscriptBlockVersion> Blocks, IReadOnlyList<TranscriptRowFacts> Rows,
    bool HasBefore, bool HasAfter, int BlockCount, long? WorkVersion);
