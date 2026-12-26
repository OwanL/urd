using System.Globalization;
using Microsoft.Extensions.AI;

namespace Urd.Core.Tools;

internal static class ToolResultProjection {
  // Match the tool row's threshold before rounding for display.
  internal static string? ElapsedHeader(TimeSpan elapsed) => elapsed < TimeSpan.FromSeconds(5) ? null
      : string.Create(CultureInfo.InvariantCulture, $"Elapsed time: {elapsed.TotalSeconds:F1}s\nOutput:\n");

  // Include the header in the text part, leaving images in order and details inspection-only.
  internal static object Content(ToolOutput output, string? header) {
    string text = header + output.Text;
    return output.Images.Count == 0 ? text : (AIContent[])[new TextContent(text), .. output.Images];
  }
}
