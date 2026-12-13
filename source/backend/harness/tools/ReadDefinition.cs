using System.Text.Json;
using System.Text.Json.Nodes;

namespace Urd.Core.Tools;

// One shared declaration per read surface. The field names also drive parsing and paging.
internal sealed class ReadDefinition {
  private const string aliasDescription = "Read UTF-8 text or a supported image. Text is paged and subject to output limits.";
  private static readonly ReadPath aliasPath = new("file_path", "Path to the file (relative or absolute).");

  internal static readonly ReadDefinition Generic = new("read",
    "Read UTF-8 text or a supported image. Prefer this to shell commands for inspecting file contents. Use offset/limit to page through large text files.",
    new("path", "Path to the file to read (relative or absolute)"),
    new("offset", "Line number to start reading from (1-indexed). Omit to start at line 1."),
    new("limit", "Maximum number of lines to read"), allowExtra: true);
  internal static readonly ReadDefinition Anthropic = new("Read", aliasDescription, aliasPath,
    new("offset", "First line, 1-based."), new("limit", "Maximum number of lines."));
  internal static readonly ReadDefinition Google = new("read_file", aliasDescription, aliasPath,
    new("start_line", "First line, 1-based and inclusive."),
    new("end_line", "Last line, 1-based and inclusive."), inclusiveEnd: true);

  private readonly ReadPath path;
  private readonly ReadLine firstLine;
  private readonly ReadLine lineLimit;
  private readonly bool inclusiveEnd;
  private readonly bool allowExtra;

  internal string Name { get; }
  internal string Description { get; }
  internal JsonElement Schema { get; }

  private ReadDefinition(string name, string description, ReadPath path, ReadLine firstLine,
      ReadLine lineLimit, bool inclusiveEnd = false, bool allowExtra = false) {
    Name = name;
    Description = description;
    this.path = path;
    this.firstLine = firstLine;
    this.lineLimit = lineLimit;
    this.inclusiveEnd = inclusiveEnd;
    this.allowExtra = allowExtra;

    var schema = new JsonObject {
      ["type"] = "object",
      ["properties"] = new JsonObject {
        [path.Name] = path.Schema,
        [firstLine.Name] = firstLine.Schema,
        [lineLimit.Name] = lineLimit.Schema
      },
      ["required"] = new JsonArray(JsonValue.Create(path.Name))
    };
    if (!allowExtra)
      schema["additionalProperties"] = false;
    Schema = JsonSerializer.SerializeToElement(schema);
  }

  internal ReadInput Parse(JsonElement arguments) {
    if (!allowExtra)
      FileToolVariant.Validate(arguments, Schema);
    string file = path.Parse(arguments);
    int first = firstLine.Parse(arguments, 1);
    int limit = lineLimit.Parse(arguments, int.MaxValue);
    if (inclusiveEnd && arguments.TryGetProperty(lineLimit.Name, out _)) {
      if (limit < first)
        throw new ArgumentException($"{lineLimit.Name} must be greater than or equal to {firstLine.Name}.");
      limit = limit - first + 1;
    }
    return new(file, first, limit, firstLine.Name);
  }

  private sealed record ReadPath(string Name, string Description) {
    internal JsonObject Schema => new() { ["type"] = "string", ["description"] = Description };
    internal string Parse(JsonElement arguments) => ToolArguments.RequireString(arguments, Name);
  }

  private sealed record ReadLine(string Name, string Description) {
    private const int minimum = 1;
    internal JsonObject Schema => new() { ["type"] = "integer", ["minimum"] = minimum, ["description"] = Description };
    internal int Parse(JsonElement arguments, int fallback) => ToolArguments.OptionalInteger(arguments, Name, minimum, fallback);
  }
}

internal readonly record struct ReadInput(string Path, int Offset, int Limit, string ContinuationArgument);
