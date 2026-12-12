using System.Text;

namespace Urd.Core.Tools;

// Replaying a cursor reads the same page, even concurrently. Retain up to four recent documents
// within one document's byte budget per session.
internal sealed class WebReadPages {
  private readonly Queue<WebReadDocument> documents = new();
  private readonly Lock gate = new();

  public ToolOutput Start(WebReadDocument document) {
    ArgumentOutOfRangeException.ThrowIfGreaterThan(document.Payload.LongLength, WebReadLimits.MaxInputBytes);
    lock (gate) {
      while (documents.Count != 0 && (documents.Count >= 4 ||
          documents.Sum(item => item.Payload.Length) + document.Payload.Length > WebReadLimits.MaxInputBytes))
        documents.Dequeue();
      documents.Enqueue(document);
      return Render(document, 0);
    }
  }

  public ToolOutput Read(string url, string cursor) {
    lock (gate) {
      foreach (WebReadDocument document in documents) {
        if (document.Url == url && document.Offsets.TryGetValue(cursor, out int offset))
          return Render(document, offset);
      }
    }
    return new ToolOutput("web_read cursor invalid or expired for this URL. Read the original URL without a cursor to fetch again.",
      [], IsError: true);
  }

  private static ToolOutput Render(WebReadDocument document, int offset) {
    byte[] bytes = document.Payload;
    int end = Math.Min(offset + WebReadLimits.InlineTextBytes, bytes.Length);
    // Leave room for the URL, title, cursor and extraction notices under the shared output limit.
    int lines = ToolOutputLimits.MaxLines - 8;
    for (int i = offset; i < end; i++) {
      if (bytes[i] == '\n' && --lines == 0) {
        end = i + 1;
        break;
      }
    }
    string? next = null;
    if (end < bytes.Length) {
      // Back up to the start of the next complete UTF-8 scalar.
      while ((bytes[end] & 0xC0) == 0x80)
        end--;
      if (!document.Cursors.TryGetValue(end, out next)) {
        next = Guid.NewGuid().ToString("N");
        document.Cursors.Add(end, next);
        document.Offsets.Add(next, end);
      }
    }
    return WebReadOutput.Page(document, Encoding.UTF8.GetString(bytes, offset, end - offset), next);
  }
}

internal sealed record WebReadDocument(string Url, WebPageVisit Visit, string Kind, string Header, byte[] Payload, bool Truncated) {
  public Dictionary<string, int> Offsets { get; } = new(StringComparer.Ordinal);
  public Dictionary<int, string> Cursors { get; } = new();
}
