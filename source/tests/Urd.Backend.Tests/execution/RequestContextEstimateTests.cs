using Microsoft.Extensions.AI;
using Urd.Core.Execution;
using Xunit;
using static Urd.Backend.Tests.Support.TestAsync;

namespace Urd.Backend.Tests.Execution;

// Counts the unmeasured source messages and streamed output without replaying a provider run.
public sealed class RequestContextEstimateTests {
  [Fact]
  public async Task CheckpointCountsOnlyTheOriginalSuffixBeforeAddingStreamedOutput() {
    ChatMessage suffix = new(ChatRole.Tool, [new TextContent("new lookup result")]);
    var suffixReady = Signal();
    await using var baseline = new RequestContextEstimate((_, _) => {
      suffixReady.TrySetResult();
      return Task.CompletedTask;
    });
    baseline.Prepare([suffix], new(), [suffix]);
    await suffixReady.Task.WaitAsync(TestTimeout);
    long suffixTokens = Assert.IsType<long>(baseline.UsedTokens);

    const long measured = 200;
    var estimateReady = Signal();
    await using var estimate = new RequestContextEstimate((_, _) => {
      estimateReady.TrySetResult();
      return Task.CompletedTask;
    }, (measured, 1));
    ChatMessage original = new(ChatRole.User, "already measured request");
    ChatMessage projected = new(ChatRole.System, "provider added a different message");
    estimate.Prepare([original, suffix, projected], new() { Instructions = "already measured instructions" },
        [original, suffix]);
    await estimateReady.Task.WaitAsync(TestTimeout);
    Assert.Equal(measured + suffixTokens, estimate.UsedTokens);

    await estimate.ObserveAsync(new ChatResponseUpdate { Contents = [new TextContent("visible response")] });
    long withText = Assert.IsType<long>(estimate.UsedTokens);
    Assert.True(withText > measured + suffixTokens);
    await estimate.ObserveAsync(new ChatResponseUpdate {
      AdditionalProperties = new() { [RequestContextEstimate.ToolArgumentDeltaProperty] = BinaryData.FromString("{\"key\":\"value\"}") }
    });
    await estimate.FlushAsync();
    Assert.True(estimate.UsedTokens > withText);
  }
}
