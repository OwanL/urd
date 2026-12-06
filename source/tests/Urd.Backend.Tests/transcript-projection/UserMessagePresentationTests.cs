using Urd.Core.Sessions;
using Urd.Core.TranscriptProjection;
using Xunit;

namespace Urd.Backend.Tests.TranscriptProjection;

public sealed class UserMessagePresentationTests {
  [Fact]
  public void UsesCommittedUserMarkdownAndKeepsImages() {
    var id = Guid.NewGuid();
    var images = new[] { new UserImage(Guid.NewGuid(), 320, 200) };
    const string text = "# Heading\n\n**bold** [link][ref] ![local](./image.png)\n\n[ref]: https://example.com";
    var result = UserMessagePresentation.Create(id, text, images, CancellationToken.None);
    var expected = TranscriptMarkdownFormatter.Format(text, new(id, id, 0), false, CancellationToken.None)
        .Select(block => block.ContentStamp);
    Assert.False(result.Truncated);
    Assert.Equal(expected, result.Markdown.Select(block => block.ContentStamp));
    Assert.Equal(images, result.Images);
  }

  [Fact]
  public void LargeSourceReturnsExplicitBoundedFallback() {
    var result = UserMessagePresentation.Create(Guid.NewGuid(), new string('x', 64 * 1024 + 1), [], CancellationToken.None);
    Assert.True(result.Truncated);
    Assert.Empty(result.Markdown);
  }
}
