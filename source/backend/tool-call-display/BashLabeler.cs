using System.Text.Json;
using System.Text.RegularExpressions;

namespace Urd.Core.ToolCallDisplay;

internal static class BashLabeler {
  private const int ExcerptLength = 56;

  // Only unambiguous, literal setup commands are eligible. This is deliberately not a shell parser.
  private static readonly Regex LeadingSetup = new(
    @"\A\s*(?:(?:cd[ \t]+[a-zA-Z0-9_./~][a-zA-Z0-9_./~-]*|export[ \t]+PATH=(?:[a-zA-Z0-9_./:~-]|\$PATH|\$\{PATH\})+)[ \t]*(?:&&|;)[ \t]*)+",
    RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
  private static readonly Regex GitStatusDisplayFlags = new(
    @"\A[ \t]*git[ \t]+status(?<flags>(?:[ \t]+(?:-s|-b|-sb|--short|--branch))+)[ \t]*\z",
    RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

  internal static ToolCallLabel Create(JsonElement arguments) {
    if (!TryGetCommand(arguments, out string command, out bool truncated))
      return ToolCallLabels.CreateLabel(ToolCallIcon.Terminal, "", null, null);

    if (!truncated)
      command = SkipSimpleLeadingSetup(command);
    string excerpt = ToolCallLabelText.OneLine(truncated ? command + "…" : command, ExcerptLength);
    if (!truncated && !excerpt.EndsWith('…')) {
      Match status = GitStatusDisplayFlags.Match(command);
      if (status.Success) {
        Group flags = status.Groups["flags"];
        return ToolCallLabels.CreateLabel(ToolCallIcon.Terminal, command[..flags.Index], flags.Value, null);
      }
    }
    return ToolCallLabels.CreateLabel(ToolCallIcon.Terminal, excerpt, null, null);
  }

  private static string SkipSimpleLeadingSetup(string command) {
    Match setup = LeadingSetup.Match(command);
    if (!setup.Success)
      return command;

    string remainder = command[setup.Length..];
    // Reject compound or dynamic shell syntax rather than guessing at its boundaries.
    if (string.IsNullOrWhiteSpace(remainder) || remainder.TrimStart().StartsWith('#') ||
        remainder.IndexOfAny([';', '|', '&', '\r', '\n', '(', ')', '`']) >= 0)
      return command;
    return remainder;
  }

  private static bool TryGetCommand(JsonElement arguments, out string command, out bool truncated) {
    command = "";
    truncated = false;
    if (!ToolCallExcerpt.TryGetProperty(arguments, "command", out JsonElement value))
      return false;
    if (value.ValueKind == JsonValueKind.String) {
      command = value.GetString()!;
      return true;
    }
    if (ToolCallExcerpt.IsTruncated(value) && value.TryGetProperty("$truncated", out JsonElement prefix) &&
        prefix.ValueKind == JsonValueKind.String) {
      command = prefix.GetString()!;
      truncated = true;
      return true;
    }
    return false;
  }
}
