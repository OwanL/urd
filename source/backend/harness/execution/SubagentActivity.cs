using Microsoft.Extensions.AI;
using Urd.Core.Sessions;

namespace Urd.Core.Execution;

// Transient, bounded observations for a child execution. Never reads its transcript.
internal sealed class SubagentActivity {
  private const int TextLimit = 240;
  private readonly Lock gate = new();
  private SubagentActivityValue? latest;
  private SubagentActivityValue? beforeResponse;
  private bool latestFromResponse;

  internal void ObserveTool(string name) {
    lock (gate) {
      latest = new("lastTool", Limit(name));
      latestFromResponse = false;
    }
  }

  internal void BeginResponse() {
    lock (gate) {
      beforeResponse = latest;
      latestFromResponse = false;
    }
  }

  internal void RetractResponse() {
    lock (gate) {
      if (latestFromResponse)
        latest = beforeResponse;
      latestFromResponse = false;
    }
  }

  internal void Observe(ChatResponseUpdate update) {
    lock (gate) {
      foreach (AIContent content in update.Contents) {
        (string Kind, string? Text) item = content switch {
          TextReasoningContent reasoning => ("reasoning", reasoning.Text),
          TextContent output => ("text", output.Text),
          _ => ("", null)
        };
        if (string.IsNullOrEmpty(item.Text) || (string.IsNullOrWhiteSpace(item.Text) && (!latestFromResponse || latest?.Kind != item.Kind)))
          continue;
        if (latestFromResponse && latest?.Kind == item.Kind && latest.Text.Length >= TextLimit)
          continue;
        string text = latestFromResponse && latest?.Kind == item.Kind
            ? Limit(latest.Text + Limit(item.Text)) : Limit(item.Text);
        if (latestFromResponse && latest?.Kind == item.Kind && latest.Text == text)
          continue;
        latest = new(item.Kind, text);
        latestFromResponse = true;
      }
    }
  }

  internal SubagentActivityValue? Read() {
    lock (gate)
      return latest;
  }

  internal static string Limit(string text) {
    int length = Math.Min(text.Length, TextLimit);
    if (length < text.Length && length > 0 && char.IsHighSurrogate(text[length - 1]))
      length--;
    return text[..length];
  }
}
