using System.Text;
using System.Text.Json;

namespace Urd.Core.Tools;

// Creates or replaces a UTF-8 file, ordered with other Urd mutations of that path.
internal sealed class WriteTool(FileMutationQueue files) : FileMutationTool<string>(files) {
  public override string Name => "write";
  public override string Description => "Write UTF-8 content to a file, creating parent directories. Use for new files or complete rewrites.";
  public override JsonElement ParametersSchema { get; } = ToolSchema.Parse("""
    {
      "type": "object",
      "properties": {
        "path": { "type": "string", "description": "Path to the file to write (relative or absolute)" },
        "content": { "type": "string", "description": "Content to write to the file" }
      },
      "required": ["path", "content"]
    }
    """);
  private const int MaxBufferBytes = 64 * 1024;
  private static readonly UTF8Encoding utf8 = new(false, true);

  protected override string ParseChange(JsonElement arguments) => ToolArguments.RequireString(arguments, "content");

  protected override async Task<FileSaveResult> ApplyAsync(
      string absolutePath, string content, CancellationToken cancellation) {
    cancellation.ThrowIfCancellationRequested();
    int byteCount = utf8.GetByteCount(content);
    await AtomicFileSave.SaveAsync(absolutePath, create: true,
        (_, stage, token) => WriteContentAsync(stage, content.AsMemory(), byteCount, token), cancellation).ConfigureAwait(false);
    string size = byteCount == 1 ? "1 byte" : $"{byteCount} bytes";
    return new FileSaveResult($"Wrote {size}.");
  }

  private static async Task WriteContentAsync(
      Stream stage, ReadOnlyMemory<char> content, int byteCount, CancellationToken cancellation) {
    byte[] buffer = new byte[Math.Min(byteCount, MaxBufferBytes)];
    Encoder encoder = utf8.GetEncoder();
    while (!content.IsEmpty) {
      encoder.Convert(content.Span, buffer, flush: true, out int chars, out int bytes, out _);
      await stage.WriteAsync(buffer.AsMemory(0, bytes), cancellation).ConfigureAwait(false);
      content = content[chars..];
    }
  }
}
