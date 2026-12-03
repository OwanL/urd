using Urd.Core.MarkdownRendering;
using Urd.Core.TranscriptProjection;
using Xunit;

namespace Urd.Backend.Tests;

public sealed class TranscriptMarkdownReferenceGateTests {
  [Theory]
  [InlineData("[jump][ReF]\n\n", "[jump]")]
  [InlineData("![image][ReF]\r\n\r\n", "[image]")]
  [InlineData("[ReF]: /first\n[ref]: /second\n", "[ReF]")]
  [InlineData("é🌿\n\n~~~\n[not a use]\n~~~\n\n[reference]\n", "[reference]")]
  [InlineData("é🌿\n\n<!-- [not a use] -->\n\n[reference]\n", "[reference]")]
  [InlineData("é🌿\n\n    [not a definition]: /unused\n\n[reference]\n", "[reference]")]
  [InlineData("~~~\n[x]\n~~~\n\n<!-- [y] -->\n\nPlain text\n", null)]
  [InlineData("Plain text with no brackets\n", null)]
  [InlineData("[a link](https://example.test/) and `literal [x]`\n", null)]
  public void FindsSyntaxThatCannotBeSettledWithoutTrackingItsReferences(string source, string? marker) {
    int expected = marker is null ? source.Length : source.IndexOf(marker, StringComparison.Ordinal);
    Assert.Equal(expected, TranscriptMarkdownReferenceGate.FindBarrier(source,
      MarkdownParser.ParseProjection(source, localImages: true)));
  }

}
