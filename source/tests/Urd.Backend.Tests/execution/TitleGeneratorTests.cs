using Microsoft.Extensions.AI;
using Urd.Backend.Tests.Support;
using Urd.Core.Execution;
using Xunit;
using static Urd.Backend.Tests.Support.ScriptedResponses;
using static Urd.Backend.Tests.Support.TestAsync;

namespace Urd.Backend.Tests.Execution;

public sealed class TitleGeneratorTests {
  [Fact]
  public void ValidityCountsUnicodeScalarsUpToThirtyAndRejectsControlOrWhitespace() {
    Assert.Equal(30, TitleGenerator.MaximumCharacters);
    Assert.True(TitleGenerator.IsValid(new string('a', 30)));
    Assert.True(TitleGenerator.IsValid("🧭" + new string('a', 29))); // 30 runes in 31 UTF-16 units
    Assert.False(TitleGenerator.IsValid(new string('a', 31)));
    Assert.False(TitleGenerator.IsValid("🧭" + new string('a', 30)));
    Assert.False(TitleGenerator.IsValid(" orbit "));
    Assert.False(TitleGenerator.IsValid("a\tb"));
    Assert.False(TitleGenerator.IsValid(""));
    Assert.False(TitleGenerator.IsValid("  "));
  }

  [Fact]
  public void FallbackCollapsesWhitespaceAndControlCharactersAndKeepsThirtyScalars() {
    Assert.Equal("first prompt here", TitleGenerator.CreateFallback("  first \r\n prompt \t here  "));
    Assert.Equal("a b c", TitleGenerator.CreateFallback("a\u0000b\u0007\nc\t\t "));
    Assert.Null(TitleGenerator.CreateFallback(" \u0007\t \u0001"));
    Assert.Equal(new string('a', 29) + "🧭", TitleGenerator.CreateFallback(new string('a', 29) + "🧭🧭🧭"));
  }

  [Fact]
  public void FallbackStopsAtThirtyScalarsBeforeLongSuffixes() {
    string prefix = new string('a', 29);
    Assert.Equal(prefix, TitleGenerator.CreateFallback(prefix + " \t" + new string('b', 120_000)));
    Assert.Equal(prefix + "🧭", TitleGenerator.CreateFallback(prefix + "🧭" + new string('b', 120_000)));
  }

  [Theory]
  [InlineData("Browser Slot Timeout Audit", null, "Browser Slot Timeout Audit")]
  [InlineData("Invalid\ntitle", "Title Repair", "Title Repair")]
  [InlineData("Session Title Generation Retry", null, "Session Title Generation Retry")]
  [InlineData("Session Title Generation Change", "\r\nTitle Generation\n", "Title Generation")]
  [InlineData("Session Title Generation Change", "Session Title Generation Change", "Session Title Generation")]
  [InlineData("Session Title Generation Change", "Browser Slot Timeout Audit Fix Review", "Browser Slot Timeout Audit Fix")]
  [InlineData("Session Title Generation Change", "abcdefghijklmnopqrstuvwxyz123🧭x", "abcdefghijklmnopqrstuvwxyz123🧭")]
  [InlineData("Session Title Generation Change", "A long explanation instead of a title\nMore text", null)]
  public async Task GenerationTargetsTwentyAndShortensOnlyAnOverlongCorrection(
      string first, string? retry, string? expected) {
    var mainWaiting = Signal();
    var mainRelease = Signal();
    var main = new ScriptedChatClient(token => Paused(mainWaiting, mainRelease, token));
    await using var fixture = new ExecutionFixture(main);
    Guid execution = await fixture.StartExecutionAsync("first main input");
    await mainWaiting.Task.WaitAsync(TestTimeout);

    var answers = new Queue<string>(retry is null ? [first] : [first, retry]);
    var client = new ScriptedChatClient(token => TextUpdates([answers.Dequeue()], token));
    var runner = new SessionLoop(fixture.Session.Recorder, _ => client, [], fixture.Session.WorkingDirectory);
    try {
      Task<string> generation = TitleGenerator.GenerateAsync(runner, TestLlmSelection.DefaultResolution,
          "name this session", CancellationToken.None).WaitAsync(TestTimeout);
      if (expected is null)
        await Assert.ThrowsAsync<InvalidDataException>(() => generation);
      else
        Assert.Equal(expected, await generation);

      Assert.Equal(retry is null ? 1 : 2, client.Calls);
      Assert.Equal(0, client.DisposeCalls);
      AssertTarget(client.Requests[0][0]);
      if (retry is not null) {
        ChatMessage correction = client.Requests[1][^1];
        Assert.Equal(ChatRole.User, correction.Role);
        AssertTarget(correction);
      }
    } finally {
      mainRelease.TrySetResult();
      await fixture.Session.WaitForExecutionFinishAsync(execution).WaitAsync(TestTimeout);
    }
  }

  private static void AssertTarget(ChatMessage message) {
    Assert.Contains("20 characters", message.Text, StringComparison.Ordinal);
    Assert.DoesNotContain("30", message.Text, StringComparison.Ordinal);
  }
}
