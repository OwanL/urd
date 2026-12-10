using System.Text;

namespace Urd.Server;

internal sealed class BuildLog(int maxLines, int maxBytes) {
  private readonly Lock gate = new();
  private readonly Queue<(string Text, int Size)> lines = new();
  private int bytes;

  internal void Add(string line) {
    int start = Math.Max(0, line.Length - maxBytes + 1);
    for (int size = Encoding.UTF8.GetByteCount(line.AsSpan(start)); size >= maxBytes;) {
      int length = char.IsSurrogatePair(line, start) ? 2 : 1;
      size -= Encoding.UTF8.GetByteCount(line.AsSpan(start, length));
      start += length;
    }
    if (start < line.Length && char.IsLowSurrogate(line[start]))
      start++;
    string text = line[start..];
    int cost = Encoding.UTF8.GetByteCount(text) + 1;
    lock (gate) {
      lines.Enqueue((text, cost));
      bytes += cost;
      while (lines.Count > maxLines || bytes > maxBytes)
        bytes -= lines.Dequeue().Size;
    }
  }

  internal string Snapshot() {
    lock (gate)
      return string.Join('\n', lines.Select(line => line.Text));
  }
}
