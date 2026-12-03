using System.Text.Json;
using System.Text.Json.Serialization;

namespace Urd.Core.TranscriptProjection;

// Budget measurement, stamps and wire encoding must use the same representation.
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(TranscriptMarkdownBlock))]
internal sealed partial class TranscriptMarkdownJson : JsonSerializerContext;
