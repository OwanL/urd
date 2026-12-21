using System.Text;
using System.Text.Json;

namespace Urd.Core.Tools;

// Matches every replacement against one original snapshot without normalizing untouched text.
internal sealed class EditTool(FileMutationQueue files) : FileMutationTool<JsonElement>(files) {
  public override string Name => "edit";
  public override string Description => """
    Replace exact, unique, non-overlapping text in one file. Batch separate replacements in one call; combine nearby changes into one replacement if their match text would overlap. Edits match the original snapshot; no fuzzy matching.
    """;
  public override JsonElement ParametersSchema { get; } = ToolSchema.Parse("""
    {
      "type": "object",
      "properties": {
        "path": { "type": "string", "description": "Path to the file to edit (relative or absolute)" },
        "edits": {
          "type": "array",
          "minItems": 1,
          "description": "Non-overlapping replacements, each matched against the original file, not incrementally.",
          "items": {
            "type": "object",
            "properties": {
              "oldText": { "type": "string", "minLength": 1, "description": "Use the smallest exact text that is unique in the original file. CRLF and LF are equivalent." },
              "newText": { "type": "string", "description": "Replacement text" }
            },
            "required": ["oldText", "newText"]
          }
        }
      },
      "required": ["path", "edits"]
    }
    """);

  protected override JsonElement ParseChange(JsonElement arguments) {
    if (!arguments.TryGetProperty("edits", out JsonElement edits) || edits.ValueKind != JsonValueKind.Array
        || edits.GetArrayLength() == 0)
      throw new ArgumentException("edits must contain at least one replacement.");
    return edits;
  }

  protected override async Task<FileSaveResult> ApplyAsync(
      string absolutePath, JsonElement edits, CancellationToken cancellation) {
    await FileEdits.ApplyAsync(absolutePath, edits, cancellation).ConfigureAwait(false);
    int count = edits.GetArrayLength();
    string blocks = count == 1 ? "1 block" : $"{count} blocks";
    return new FileSaveResult($"Replaced {blocks}.");
  }

  protected override string FailureMessage(Exception error) => error is DecoderFallbackException
      ? "file is not valid UTF-8. No changes were written." : base.FailureMessage(error);
}
