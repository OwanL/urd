using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;
using Urd.Core.Execution;
using Urd.Core.Providers;
using Urd.Core.Tools;

namespace Urd.Core.Storage;

// Persists one tool output; images are managed bytes, details remain inspection-only.
internal sealed class ToolResultCodec(ToolImageStore images) {
  private static readonly JsonSerializerOptions json = new(JsonSerializerDefaults.Web) {
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
  };

  internal string Write(ToolOutput output) {
    ArgumentNullException.ThrowIfNull(output);
    ArgumentNullException.ThrowIfNull(output.Text);
    ArgumentNullException.ThrowIfNull(output.Images);
    // Freeze borrowed JSON before publishing any image; an invalid result fences its caller.
    JsonElement? details = output.Details?.Clone();
    ToolImageReference[] references = output.Images.Select(images.Save).ToArray();
    return JsonSerializer.Serialize(new ToolResultEnvelope(output.Text, references, details, output.IsError), json);
  }

  internal ToolOutput Read(string value) {
    ToolResultEnvelope saved = ReadEnvelope(value);
    return new ToolOutput(saved.Text, saved.Images.Select(images.Read).ToArray(), saved.Details, saved.IsError);
  }

  internal object ReadModelResult(string value, string? header) => ToolResultProjection.Content(Read(value), header);

  internal List<AIContent> ReadModelCompletion(BackgroundCall call, ExecutionOutcome outcome, string resultJson, string? header) {
    ToolOutput result = Read(resultJson);
    return [new TextContent(call.CompletionHeader(outcome)), new TextContent(header + result.Text), .. result.Images];
  }

  internal static string ReadModelResultText(
      TextReader reader, int? characterLimit, bool supportsImages, string prefix, out bool truncated) {
    if (characterLimit is { } limit)
      return ToolTranscriptPreview.ReadResult(reader, limit, supportsImages, prefix, out truncated);
    truncated = false;
    ToolResultEnvelope saved = ReadEnvelope(reader.ReadToEnd());
    if (!supportsImages && saved.Images.Count > 0)
      return prefix + LlmMessageProjection.AppendImageOmissionNotice(saved.Text);
    string text = saved.Text;
    foreach (ToolImageReference image in saved.Images)
      text = AppendImagePlaceholder(text, image);
    return prefix + text;
  }

  internal string Error(string message) => Write(new ToolOutput(message, [], IsError: true));

  private static ToolResultEnvelope ReadEnvelope(string value) {
    ToolResultEnvelope saved = JsonSerializer.Deserialize<ToolResultEnvelope>(value, json)
        ?? throw new InvalidDataException("Stored tool output is missing.");
    if (saved.Text is null || saved.Images is null)
      throw new InvalidDataException("Stored tool output has an invalid shape. Recreate the local database.");
    return saved;
  }

  private static string AppendImagePlaceholder(string text, ToolImageReference image) {
    string placeholder = $"[image: {image.MediaType}]";
    return text.Length == 0 ? placeholder : text + "\n" + placeholder;
  }

  // Text/images stay first and ordered for bounded transcript reads; details are never model-facing.
  private sealed record ToolResultEnvelope(
    string Text, IReadOnlyList<ToolImageReference> Images, JsonElement? Details, bool IsError);
}
