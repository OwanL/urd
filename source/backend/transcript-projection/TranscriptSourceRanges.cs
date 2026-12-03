using System.Text;
using Urd.Core.Storage;

namespace Urd.Core.TranscriptProjection;

// Repairs in one revision visit disjoint ranges in source order. Reuse a
// bounded cursor rather than reopening the committed prefix for every use.
internal sealed class TranscriptSourceRanges(IEnumerable<string> source, CancellationToken cancellation) : IDisposable {
  IEnumerator<string>? chunks;
  string chunk = "";
  int start;
  int end;
  TranscriptMarkdownTailCheckpoint.SourcePosition position;

  internal string Read(int from, int through) {
    if (chunks is null || from < start + position.Bytes) Restart();
    var result = new StringBuilder();
    while (from < through) {
      cancellation.ThrowIfCancellationRequested();
      if (from >= end) {
        NextChunk();
        continue;
      }
      position.Advance(chunk, from - start);
      int first = position.Chars;
      int to = Math.Min(end, through);
      position.Advance(chunk, to - start);
      result.Append(chunk.AsSpan(first, position.Chars - first));
      from = to;
    }
    return result.ToString();
  }

  void Restart() {
    chunks?.Dispose();
    chunks = source.GetEnumerator();
    start = end = 0;
    position = default;
  }

  void NextChunk() {
    if (!chunks!.MoveNext()) throw new InvalidDataException("The committed Markdown source is no longer available.");
    chunk = chunks.Current;
    start = end;
    end = checked(start + StorageText.StrictUtf8.GetByteCount(chunk));
    position = default;
  }

  public void Dispose() => chunks?.Dispose();
}
