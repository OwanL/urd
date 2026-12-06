using System.Text;
using Urd.Core.MarkdownRendering;
using Urd.Core.TranscriptProjection;

namespace Urd.Core.Sessions;

// A bounded, disposable preview; the committed transcript remains authoritative.
internal sealed record UserMessagePresentation(IReadOnlyList<TranscriptMarkdownBlock> Markdown, IReadOnlyList<UserImage> Images, bool Truncated) {
  internal const int MaxSourceBytes = 64 * 1024;
  private const int MaxEncodedBytes = 256 * 1024;

  internal static UserMessagePresentation Create(Guid submissionId, string? text, IReadOnlyList<UserImage> images,
      CancellationToken cancellation) {
    if (text is null || Encoding.UTF8.GetByteCount(text) > MaxSourceBytes)
      return new([], images, true);

    try {
      var blocks = new List<TranscriptMarkdownBlock>();
      int bytes = 0;
      var identity = new TranscriptMarkdownIdentity(submissionId, submissionId, 0);
      foreach (var block in TranscriptMarkdownFormatter.Format(text, identity, localImages: false, cancellation)) {
        bytes += TranscriptMarkdownFormatter.Encode(block).Length;
        if (bytes > MaxEncodedBytes)
          return new([], images, true);
        blocks.Add(block);
      }
      return new(blocks, images, false);
    } catch (MarkdownAncestryLimitException) {
      return new([], images, true);
    } catch (InvalidDataException) {
      return new([], images, true);
    }
  }
}
