using System.Text.Json;

namespace Urd.Core.ToolCallDisplay;

internal static class WebToolLabels {
  internal static ToolCallLabel Browser(JsonElement? arguments) {
    ToolCallExcerpt.TryGetExactString(arguments, "action", out string action);
    // Display only recognized actions, never arbitrary strings from browser arguments.
    if (action is not ("navigate" or "snapshot" or "click" or "type" or "fill_form" or "hover" or "press" or
        "select" or "back" or "tabs" or "screenshot" or "click_at" or "wait" or "upload" or "dialog" or
        "evaluate" or "fill_saved_login"))
      action = "";
    return ToolCallLabels.CreateLabel(ToolCallIcon.Browser, action.Replace('_', ' '),
      action == "navigate" ? Host(arguments) : null, null);
  }

  internal static ToolCallLabel Read(JsonElement? arguments) =>
    ToolCallLabels.CreateLabel(ToolCallIcon.WebRead, Host(arguments) ?? "", null, null);

  internal static ToolCallLabel Search(JsonElement? arguments) {
    ToolCallExcerpt.TryGetExactString(arguments, "query", out string query);
    return ToolCallLabels.CreateLabel(ToolCallIcon.WebSearch, query, null, null);
  }

  private static string? Host(JsonElement? arguments) =>
    ToolCallExcerpt.TryGetExactString(arguments, "url", out string url) &&
      Uri.TryCreate(url, UriKind.Absolute, out Uri? address) && address.Scheme is "http" or "https"
        ? address.Authority
        : null;
}
