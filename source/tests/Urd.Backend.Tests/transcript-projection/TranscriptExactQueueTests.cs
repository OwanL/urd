using System.Threading.Channels;
using Urd.Core.Sessions;
using Urd.Core.TranscriptProjection;
using Xunit;

namespace Urd.Backend.Tests.TranscriptProjection;

public sealed class TranscriptExactQueueTests {
  [Fact]
  public async Task DemandDisplacesWarmHintsAndOverflowRetriesOnCompletionInOrder() {
    var started = Channel.CreateUnbounded<TranscriptExactKey>();
    var release = Channel.CreateBounded<bool>(1);
    await using var queue = new TranscriptExactQueue(async (key, cancellation) => {
      await started.Writer.WriteAsync(key, cancellation);
      await release.Reader.ReadAsync(cancellation);
      return new TranscriptProjectionError(TranscriptProjectionErrorReason.BudgetExceeded, true);
    }, _ => { });
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var overflow = Key(19);
    var completed = new TaskCompletionSource<TranscriptExactCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
    queue.Completed += notice => {
      if (notice.Version != 1)
        return;
      // Simulate reconciliation happening inline, before the queue worker can advance again.
      queue.Request(overflow, warm: false, retry: false, queue.Version);
      completed.TrySetResult(notice);
    };

    var active = Key(1);
    Request(active);
    Assert.Equal(active, await started.Reader.ReadAsync(deadline.Token));
    Request(Key(2), warm: true);
    var demand = Enumerable.Range(3, 16).Select(Key).ToArray();
    foreach (var key in demand) Request(key);
    Request(demand[0]); // Another anchor for this exact source occupies no extra slot.
    Request(overflow);
    Assert.False(queue.Knows(overflow));
    Assert.False(started.Reader.TryRead(out _));

    Assert.True(release.Writer.TryWrite(true));
    var completion = await completed.Task.WaitAsync(deadline.Token);
    Assert.Equal(active.SessionId, completion.SessionId);
    Assert.Equal(1, completion.Version);
    var failure = Assert.IsType<TranscriptWindowResult.Unavailable>(queue.Request(active, warm: false, retry: false, queue.Version));
    Assert.Equal(TranscriptProjectionErrorReason.BudgetExceeded, failure.Error.Reason);
    Assert.True(queue.Knows(overflow));
    Assert.Equal(demand[0], await started.Reader.ReadAsync(deadline.Token));
    foreach (var key in demand.Skip(1).Append(overflow)) {
      Assert.True(release.Writer.TryWrite(true));
      Assert.Equal(key, await started.Reader.ReadAsync(deadline.Token));
    }

    void Request(TranscriptExactKey key, bool warm = false) =>
        Assert.Equal(key, Assert.IsType<TranscriptWindowResult.Deferred>(queue.Request(key, warm, retry: false, queue.Version)).Key);
  }

  private static TranscriptExactKey Key(int order) {
    var message = new MessageRef(Guid.NewGuid(), Guid.NewGuid(), MessageRole.Assistant, 0);
    return new(Guid.NewGuid(), new(message.MessageId, message.MessageId, order),
        new(new(message, 0, 0), new(message, 1, 0), true, true));
  }
}
