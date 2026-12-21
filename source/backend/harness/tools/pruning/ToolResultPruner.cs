using System.Text.Json;
using System.Text.RegularExpressions;

namespace Urd.Core.Tools;

// Produces the one result used for both persistence and model context.
internal static class ToolResultPruner {
  internal static ToolOutput Prune(string name, JsonElement arguments, ToolOutput output) {
    // Browser diffs and paged reads depend on the preceding text being delivered verbatim.
    if (output.IsError || output.Images.Count != 0
        || name is "browser" or "web_read" or "read" or "Read" or "read_file" or "ask_user")
      return output;

    try {
      if (output.Spill is not null)
        return name == "bash" ? CommandResultRules.GroupSpilledMatches(arguments, output) : output;

      string normalized = TextResultRules.Normalize(output.Text);
      string reduced = CommandResultRules.GroupMatches(name, arguments, normalized);
      if (reduced == normalized) reduced = TextResultRules.CollapseDuplicates(normalized);
      return reduced == output.Text ? output : output with { Text = reduced };
    } catch (RegexMatchTimeoutException) {
      return output;
    }
  }

}
