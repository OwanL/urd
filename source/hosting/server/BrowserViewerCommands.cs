using System.Text.Json;
using Microsoft.Playwright;

namespace Urd.Server;

internal static class BrowserViewerCommands {
  private const int MaxCopyLength = 65_536;
  private const int MaxCopyFrames = 32;

  internal static Task MouseAsync(ICDPSession session, string type, string button, int buttons, int clickCount, float x, float y) =>
      session.SendAsync("Input.dispatchMouseEvent", new Dictionary<string, object> {
        ["type"] = type, ["button"] = button, ["buttons"] = buttons, ["clickCount"] = clickCount, ["x"] = x, ["y"] = y
      });

  internal static async Task<string?> CopySelectionAsync(ICDPSession session, Func<bool> canContinue) {
    JsonElement? result = await session.SendAsync("Page.getFrameTree");
    if (result is not { } tree)
      return null;
    var frames = new Queue<JsonElement>();
    frames.Enqueue(tree.GetProperty("frameTree"));
    for (int visited = 0; frames.Count > 0 && visited < MaxCopyFrames && canContinue(); visited++) {
      JsonElement node = frames.Dequeue();
      JsonElement? world = await session.SendAsync("Page.createIsolatedWorld", new Dictionary<string, object> {
        ["frameId"] = node.GetProperty("frame").GetProperty("id").GetString()!,
        ["worldName"] = "urd-viewer-copy"
      });
      if (world is not { } context || !canContinue())
        return null;
      JsonElement? response = await session.SendAsync("Runtime.evaluate", new Dictionary<string, object> {
        ["contextId"] = context.GetProperty("executionContextId").GetInt32(),
        ["expression"] = ReadSelection,
        ["returnByValue"] = true
      });
      if (response is { } evaluated && evaluated.GetProperty("result").TryGetProperty("value", out JsonElement value)) {
        if (value.ValueKind == JsonValueKind.Null)
          return null;
        if (value.ValueKind == JsonValueKind.String)
          return value.GetString() is { Length: > 0 and <= MaxCopyLength } text ? text : null;
      }
      if (node.TryGetProperty("childFrames", out JsonElement children)) {
        foreach (JsonElement child in children.EnumerateArray()) {
          if (frames.Count >= MaxCopyFrames)
            break;
          frames.Enqueue(child);
        }
      }
    }
    return null;
  }

  // Use an isolated world: page scripts must not be able to replace the password type check
  // or the selection getter. Undefined means the focused selection might be in another frame.
  private static readonly string ReadSelection = $$"""
    (() => {
      if (window !== window.top && !document.hasFocus()) return undefined;
      let active = document.activeElement;
      while (active?.shadowRoot?.activeElement) active = active.shadowRoot.activeElement;
      if (active instanceof HTMLIFrameElement || active instanceof HTMLFrameElement) return undefined;
      if (active instanceof HTMLInputElement && active.type === 'password') return null;
      const limit = {{MaxCopyLength}};
      if (active instanceof HTMLInputElement || active instanceof HTMLTextAreaElement) {
        const start = active.selectionStart, end = active.selectionEnd;
        if (start != null && end != null)
          return end > start && end - start <= limit ? active.value.slice(start, end) : null;
      }
      const text = window.getSelection()?.toString();
      return text && text.length <= limit ? text : null;
    })()
    """;
}
