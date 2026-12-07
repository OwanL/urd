using OpenAI.Responses;

#pragma warning disable OPENAI001, SCME0001 // Require explicit positions from the pinned SDK's native event.

namespace Urd.Core.Providers;

// Streamed text annotations are not projected. A completed output item normally retains them for replay.
internal sealed class ResponsesAnnotationObservations {
  private const int maximumPositions = 32;
  private readonly HashSet<(int Output, int Content, int Annotation)> positions = [];

  internal void Observe(StreamingResponseOutputTextAnnotationAddedUpdate added) {
    if (positions.Count >= maximumPositions || string.IsNullOrEmpty(added.ItemId) || !IsPopulated(added.Annotation)) return;
    ref var patch = ref added.Patch;
    if (patch.TryGetValue("$.output_index"u8, out int output) && output >= 0 &&
        patch.TryGetValue("$.content_index"u8, out int content) && content >= 0 &&
        patch.TryGetValue("$.annotation_index"u8, out int annotation) && annotation >= 0)
      positions.Add((output, content, annotation));
  }

  private static bool IsPopulated(ResponseMessageAnnotation? annotation) => annotation switch {
    UriCitationMessageAnnotation uri => !string.IsNullOrWhiteSpace(uri.Uri?.OriginalString),
    FileCitationMessageAnnotation file => !string.IsNullOrWhiteSpace(file.FileId),
    ContainerFileCitationMessageAnnotation file => !string.IsNullOrWhiteSpace(file.FileId),
    FilePathMessageAnnotation file => !string.IsNullOrWhiteSpace(file.FileId),
    _ => false
  };

  internal bool HasMissingAnnotation(ResponseItem[] items) {
    foreach (var (output, content, annotation) in positions) {
      if (output >= items.Length || items[output] is not MessageResponseItem message || content >= message.Content.Count ||
          message.Content[content].OutputTextAnnotations is not { } annotations || annotation >= annotations.Count ||
          annotations[annotation] is null) return true;
    }
    return false;
  }
}

#pragma warning restore OPENAI001, SCME0001
