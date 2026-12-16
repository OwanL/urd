using System.Text.Json;
using Urd.Server;
using Xunit;

namespace Urd.Backend.Tests.Hosting;

public sealed class TranscriptFrameEncodingTests {
  [Fact]
  public void MultipartRetainsOrderedRecordsAndExactBoardCursorWithinQueueBudget() {
    var input = Data(Enumerable.Range(0, 12).Select(index => Draft(index, new string('é', 2650))).ToArray());
    var frames = TranscriptFrameEncoding.Batch("transcriptDelta", input);
    Assert.InRange(frames.Length, 2, TranscriptFrame.MaxParts);
    Assert.InRange(frames.Sum(frame => frame.Bytes), 1, SessionEventQueue.MaxTranscriptBytes);
    var orders = new List<int>();
    for (int index = 0; index < frames.Length; index++) {
      var frame = frames[index];
      Assert.InRange(frame.Bytes, 1, TranscriptFrame.MaxBytes);
      using var json = JsonDocument.Parse(frame.Body);
      var part = json.RootElement;
      Assert.Equal(index, part.GetProperty("partIndex").GetInt32());
      Assert.Equal(frames.Length, part.GetProperty("partCount").GetInt32());
      Assert.Equal(7, part.GetProperty("sequence").GetInt64());
      Assert.Equal(6, part.GetProperty("baseSequence").GetInt64());
      Assert.Equal("1234", part.GetProperty("watermark").GetString());
      Assert.Equal(input.PlacedInputIds!.Single(), part.GetProperty("placedInputIds")[0].GetGuid());
      orders.AddRange(part.GetProperty("drafts").EnumerateArray().Select(draft => draft.GetProperty("order").GetInt32()));
    }
    Assert.Equal(Enumerable.Range(0, 12), orders);
  }

  [Fact]
  public void NearLimitRecordIsMeasuredByEncodedBytesNotWriterCapacityHint() {
    var data = Data([Draft(0, new string('x', 46_000))]);
    var frame = Assert.Single(TranscriptFrameEncoding.Batch("transcriptDelta", data));
    Assert.InRange(frame.Bytes, 46_000, TranscriptFrame.MaxBytes);
  }

  [Theory]
  [InlineData(1, 200_000)] // One escaped value cannot fit a physical frame.
  [InlineData(21, 4000)] // Individually bounded records cannot overrun the page queue as a batch.
  public void RefusesOversizedPhysicalRecordOrLogicalBatch(int count, int escapedLength) {
    string head = new('漢', escapedLength);
    var input = Data(Enumerable.Range(0, count).Select(index => Draft(index, head)).ToArray());
    Assert.Throws<InvalidDataException>(() => TranscriptFrameEncoding.Batch("transcriptDelta", input));
  }

  private static TranscriptFrameData Data(TranscriptDraftFrame[] drafts) {
    var session = Guid.NewGuid();
    var boot = Guid.NewGuid();
    return new(session, Guid.NewGuid(), 9, 1, 7,
        Drafts: drafts.Select(draft => draft with { Session = session, Boot = boot }).ToArray(),
        PlacedInputIds: [Guid.NewGuid()], BaseSequence: 6, Watermark: "1234");
  }

  private static TranscriptDraftFrame Draft(int order, string head) => new(Guid.NewGuid(), Guid.NewGuid(), 1,
      Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "call", "tool", order, "drafting", head.Length, head, "", null);
}
