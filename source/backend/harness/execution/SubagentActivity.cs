using System.Text.Json;
using Microsoft.Extensions.AI;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Urd.Core.ToolCallDisplay;
using Urd.Core.Tools;
using Urd.Core.TranscriptProjection;

namespace Urd.Core.Execution;

// Transient, bounded observations for a child execution. Never reads its transcript.
internal sealed class SubagentActivity {
  private const int TextLimit = 240;
  private readonly Lock gate = new();
  private readonly Guid sourceId = Guid.NewGuid();
  private (SubagentActivityValue Source, SubagentActivityValue Value)? presentation;
  private SubagentActivityValue? latest;
  private SubagentActivityValue? beforeResponse;
  private bool latestFromResponse;

  internal void ObserveTool(string name, ToolCallLabel? label = null) {
    lock (gate) {
      latest = new("lastTool", Limit(name), Limit(name), label);
      latestFromResponse = false;
    }
  }

  internal static ToolCallLabel CreateToolLabel(LlmToolCall call, string? workingDirectory) {
    try {
      ToolArgumentsExcerpt.TryCreate(call.Arguments, out string? excerpt);
      if (call.Name is SubagentTool.ToolName or "subagent_silent") {
        string? detail = null;
        if (ToolCallExcerpt.TryParse(excerpt, out JsonDocument? document)) {
          using (document) {
            JsonElement arguments = document!.RootElement;
            if (ToolCallExcerpt.TryGetExactString(arguments, "task", out string task))
              detail = task;
            else if (ToolCallExcerpt.TryGetProperty(arguments, "task", out JsonElement value) &&
                ToolCallExcerpt.IsTruncated(value) && value.TryGetProperty("$truncated", out JsonElement prefix) &&
                prefix.ValueKind == JsonValueKind.String)
              detail = prefix.GetString();
          }
        }
        return ToolCallLabels.CreateLabel(ToolCallIcon.Generic, call.Name, detail, null);
      }
      return ToolCallLabels.Create(call.Name, excerpt, workingDirectory) with { Path = null };
    } catch {
      return ToolCallLabels.Create(call.Name, null, null) with { Path = null };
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
    lock (gate) {
      if (latest is not { Kind: "text" or "reasoning" } snapshot)
        return latest;
      if (presentation is { } cached && ReferenceEquals(cached.Source, snapshot))
        return cached.Value;

      // The wire serializer projects a captured observation after the session and observation locks are released.
      string text = snapshot.Text;
      Guid id = sourceId;
      var value = snapshot with {
        MarkdownPreview = new(() => TranscriptMarkdownPreview.Format(text, id, singleBlock: true)?[0])
      };
      presentation = (snapshot, value);
      return value;
    }
  }

  internal static string Limit(string text) {
    int length = Math.Min(text.Length, TextLimit);
    if (length < text.Length && length > 0 && char.IsHighSurrogate(text[length - 1]))
      length--;
    return text[..length];
  }
}
