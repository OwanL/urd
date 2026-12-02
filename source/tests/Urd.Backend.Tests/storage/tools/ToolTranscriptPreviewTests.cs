using System.Text.Json;
using Microsoft.Extensions.AI;
using Urd.Backend.Tests.Support;
using Urd.Core.Execution;
using Urd.Core.Storage;
using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Storage;

public sealed class ToolTranscriptPreviewTests {
  [Fact]
  public void InputStopsAfterTheFirstOmittedCodeUnitWithoutSplittingASurrogatePair() {
    using var reader = new CanaryReader("abc🙂");
    Assert.Equal("abc", ToolTranscriptPreview.ReadText(reader, 4, out bool truncated));
    Assert.True(truncated);
    Assert.Equal(5, reader.Consumed);
  }

  [Theory]
  [InlineData(4, true)]
  [InlineData(5, false)]
  public void InputAtTheLimitOnlyTruncatesWhenThereIsMoreText(int limit, bool expectedTruncation) {
    using var reader = new StringReader("abc🙂");
    Assert.Equal(expectedTruncation ? "abc" : "abc🙂", ToolTranscriptPreview.ReadText(reader, limit, out bool truncated));
    Assert.Equal(expectedTruncation, truncated);
  }

  [Fact]
  public void OutputStopsInsideEscapedTextBeforeReadingImagesOrDetails() {
    const string readable = """{"text":"ab\n\uD83D\uDE42""";
    using var reader = new CanaryReader(readable);
    var codec = new ToolResultCodec(new ToolImageStore(Path.GetTempPath()));
    Assert.Equal("ab\n", codec.ReadModelResultText(reader, 4, supportsImages: true, out bool truncated));
    Assert.True(truncated);
    Assert.Equal(readable.Length, reader.Consumed);
  }

  [Fact]
  public void CompletionCanTruncateWithinItsHeaderWithoutReadingTheResult() {
    using var reader = new CanaryReader(string.Empty);
    var codec = new ToolResultCodec(new ToolImageStore(Path.GetTempPath()));
    Assert.Equal("Results", codec.ReadModelCompletionText("id", "tool", ExecutionOutcome.Failed,
        reader, 7, supportsImages: true, out bool truncated));
    Assert.True(truncated);
    Assert.Equal(0, reader.Consumed);
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public void FirstImageCanProveTruncationWithoutReadingItsReference(bool supportsImages) {
    const string readable = """{"text":"done","images":[{""";
    using var reader = new CanaryReader(readable);
    Assert.Equal("done\n[", ToolTranscriptPreview.ReadResult(reader, 6, supportsImages, string.Empty,
        out bool truncated));
    Assert.True(truncated);
    Assert.Equal(readable.Length - 1, reader.Consumed); // Only peeks at the first reference.
  }

  [Fact]
  public void ImagePreviewStopsMidMediaType() {
    string readable = "{\"text\":\"\",\"images\":[{\"hash\":\"" + new string('0', 64) + "\",\"mediaType\":\"image/";
    using var reader = new CanaryReader(readable);
    Assert.Equal("[image: image", ToolTranscriptPreview.ReadResult(reader, 13, supportsImages: true, string.Empty,
        out bool truncated));
    Assert.True(truncated);
    Assert.Equal(readable.Length, reader.Consumed);
  }

  [Fact]
  public void OutputThatFitsDoesNotReadInspectionDetails() {
    const string readable = """{"text":"done","images":[]""";
    using var reader = new CanaryReader(readable);
    Assert.Equal("done", ToolTranscriptPreview.ReadResult(reader, 4, supportsImages: true, string.Empty,
        out bool truncated));
    Assert.False(truncated);
    Assert.Equal(readable.Length - 1, reader.Consumed);
  }

  [Theory]
  [InlineData(true, false, "Line 1\n\"🙂\"")]
  [InlineData(false, false, "Line 1\n\"🙂\"")]
  [InlineData(true, true, "Line 1\n\"🙂\"")]
  [InlineData(false, true, "Line 1\n\"🙂\"")]
  [InlineData(true, true, "")]
  [InlineData(false, true, "")]
  public void PreviewsMatchFullProjectionAtEveryBoundary(bool supportsImages, bool returned, string text) {
    using var database = new TemporaryDatabase();
    var codec = new ToolResultCodec(new ToolImageStore(database.Path + ".tool-images"));
    string value = codec.Write(new ToolOutput(text,
        [new DataContent(new byte[] { 1 }, "image/png"), new DataContent(new byte[] { 2 }, "image/jpeg")],
        JsonSerializer.SerializeToElement(new { secret = "inspection only" })));
    string separator = text.Length == 0 ? "" : "\n";
    string images = supportsImages ? separator + "[image: image/png]\n[image: image/jpeg]"
        : "\n[Images omitted because the current model does not support images.]";
    string expected = (returned ? "Results from background fake call, ID: id (cancelled)\n" : "") + text + images;

    Assert.Equal(expected, Read(null, out bool fullTruncated));
    Assert.False(fullTruncated);
    for (int limit = 0; limit <= expected.Length; limit++) {
      int retained = limit > 0 && char.IsHighSurrogate(expected[limit - 1]) ? limit - 1 : limit;
      Assert.Equal(expected[..retained], Read(limit, out bool truncated));
      Assert.Equal(limit < expected.Length, truncated);
    }

    string Read(int? limit, out bool truncated) {
      using var reader = new StringReader(value);
      return returned
          ? codec.ReadModelCompletionText("id", "fake", ExecutionOutcome.Cancelled, reader, limit, supportsImages,
              out truncated)
          : codec.ReadModelResultText(reader, limit, supportsImages, out truncated);
    }
  }

  private sealed class CanaryReader(string readable) : TextReader {
    internal int Consumed { get; private set; }

    public override int Peek() => Consumed < readable.Length ? readable[Consumed]
        : throw new InvalidOperationException("Preview read past the allowed prefix.");

    public override int Read() {
      int next = Peek();
      Consumed++;
      return next;
    }

    public override string ReadToEnd() => throw new InvalidOperationException("Preview tried to drain the reader.");
  }
}
