using Urd.Core.Sessions;
using Urd.Core.TranscriptProjection;
using Urd.Server;
using Xunit;

namespace Urd.Backend.Tests.Hosting;

public sealed class TranscriptPublicationTests {
  [Fact]
  public async Task SlowPageRejectsWholeBatchWithoutEvictingOrdinaryEventsOrReorderingFrames() {
    var queue = new SessionEventQueue();
    Guid id = Guid.NewGuid();
    var small = new TranscriptFrame("transcriptSnapshot", [1]);
    var large = new TranscriptFrame("transcriptDelta", new byte[TranscriptFrame.MaxBytes - TranscriptFrame.RequestEnvelopeBytes]);
    Assert.True(queue.EnqueueTranscript(id, [small]));
    Assert.True(queue.Enqueue(new("status", id, "idle")));
    Assert.False(queue.EnqueueTranscript(id, Enumerable.Repeat(large, 9).ToArray()));
    Assert.False(queue.IsClosed);
    var status = await queue.ReadNextAsync(TimeSpan.Zero, CancellationToken.None);
    var transcript = await queue.ReadNextAsync(TimeSpan.Zero, CancellationToken.None);
    Assert.Equal("status", status.Event?.Name);
    Assert.Same(small, transcript.Transcript?.Frame);
    Assert.True((await queue.ReadNextAsync(TimeSpan.Zero, CancellationToken.None)).Heartbeat);
  }

  [Fact]
  public void RangeRetainsExactEdgesAndSendsBodiesForNewSplice() {
    var a = new TranscriptProjectedBlock("a", 1, TranscriptProjectedKind.User);
    var b = new TranscriptProjectedBlock("b", 2, TranscriptProjectedKind.User);
    var c = new TranscriptProjectedBlock("c", 3, TranscriptProjectedKind.User);
    var d = new TranscriptProjectedBlock("d", 4, TranscriptProjectedKind.User);
    var original = TranscriptViewportUpdate.Versions(Viewport(a, b, c));

    // A reused ID with different placement must carry the new full body.
    var edited = Viewport(a, b with { EntryOrder = 3 }, c);
    var middle = TranscriptViewportUpdate.Replace(edited, TranscriptViewportUpdate.Versions(edited), original);
    Assert.Equal(new(1, 1), middle.ReplaceRange);
    Assert.IsType<TranscriptBlockBody>(Assert.Single(middle.Window.Blocks));
    Assert.Equal(3, middle.Window.BlockCount);

    var slid = Viewport(b, c, d);
    var edge = TranscriptViewportUpdate.Replace(slid, TranscriptViewportUpdate.Versions(slid), original);
    Assert.Equal(new(0, 3), edge.ReplaceRange);
    Assert.All(edge.Window.Blocks, block => Assert.IsType<TranscriptBlockBody>(block));
    Assert.Equal(new[] { "b", "c", "d" }, edge.Window.Blocks.Select(block => block.Id));

    static TranscriptViewport Viewport(params TranscriptProjectedBlock[] blocks) {
      var state = new TranscriptPositionState(Guid.Empty, 0, 0, 0, 0);
      var window = new TranscriptBlockWindow(state, TranscriptMessages.RepresentationVersion, blocks, [], false, false,
          new(state, 0, null, null));
      return new(TranscriptWatchTarget.Tail, null, window, null, null);
    }
  }
}
