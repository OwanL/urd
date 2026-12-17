using System.Text;
using System.Text.Json;
using Urd.Core.Tools;
using Xunit;
using static Urd.Backend.Tests.Support.TestAsync;

namespace Urd.Backend.Tests.Tools;

public sealed class ReadToolCallTests : IDisposable {
  private readonly string directory = Directory.CreateTempSubdirectory("urd-read-calls-").FullName;

  public void Dispose() => Directory.Delete(directory, true);

  [Fact]
  public async Task BoundedReadJoinsSplitLinesAndCountsSkippedBlocks() {
    string skipped = string.Concat(Enumerable.Repeat("skip\n", 4000));
    string selected = new string('é', 10_000) + "\t\v\f\r";
    using var input = new MemoryStream(Encoding.UTF8.GetBytes(skipped + selected + "\n" + skipped));
    ToolOutput page = await TextFilePage.ReadAsync(input, "test", 4001, 1, default);
    Assert.StartsWith(selected + "\n\n[", page.Text, StringComparison.Ordinal);
    Assert.Equal(8002, page.Details!.Value.GetProperty("totalLines").GetInt32());
    Assert.Equal(4002, page.Details.Value.GetProperty("nextOffset").GetInt32());
  }

  [Theory]
  [InlineData("\0")]
  [InlineData("\u000e")]
  [InlineData("\u009f")]
  public async Task BoundedReadStillRejectsBinaryControlsAfterThePage(string control) {
    using var input = new MemoryStream(Encoding.UTF8.GetBytes("first\n" + new string('x', 20_000) + control));
    await Assert.ThrowsAsync<ArgumentException>(() => TextFilePage.ReadAsync(input, "test", 1, 1, default));
  }

  [Fact]
  public async Task BoundedReadStillRejectsInvalidUtf8AfterThePage() {
    byte[] bytes = Encoding.UTF8.GetBytes("first\n" + new string('x', 20_000));
    bytes[^1] = 0xff;
    using var input = new MemoryStream(bytes);
    await Assert.ThrowsAsync<DecoderFallbackException>(() => TextFilePage.ReadAsync(input, "test", 1, 1, default));
  }

  [Fact]
  public async Task ConcurrentReadsShareMutationOrderButNotCallState() {
    var files = new FileMutationQueue();
    var reader = new ReadTool(files);
    using var stop = new CancellationTokenSource();
    var firstProgress = new List<ToolOutput>();
    var secondProgress = new List<ToolOutput>();
    var first = reader.CreateCall(JsonSerializer.SerializeToElement(new { path = "first" }),
        new(directory, Guid.NewGuid(), "a", false, firstProgress.Add), stop.Token);
    var second = reader.CreateCall(JsonSerializer.SerializeToElement(new { path = "second" }),
        new(directory, Guid.NewGuid(), "b", true, secondProgress.Add) { Background = true }, default);
    Assert.NotSame(first, second);
    Assert.True(second.Runtime.Context.Background);
    first.Runtime.Context.ReportProgress(new("a", []));
    second.Runtime.Context.ReportProgress(new("b", []));
    Assert.Equal("a", Assert.Single(firstProgress).Text);
    Assert.Equal("b", Assert.Single(secondProgress).Text);

    var gate = Signal();
    async Task<bool> Publish(string path) {
      await gate.Task;
      await File.WriteAllTextAsync(path, Path.GetFileName(path));
      return true;
    }
    var held = new[] { "first", "second" }.Select(name => {
      string path = Path.Combine(directory, name);
      return files.RunMutationAsync(path, _ => Publish(path), default);
    }).ToArray();
    Task<ToolOutput> cancelled = first.RunAsync();
    Task<ToolOutput> pending = second.RunAsync();
    try {
      Assert.False(cancelled.IsCompleted);
      await stop.CancelAsync();
      Assert.True((await cancelled.WaitAsync(TestTimeout)).CancellationObserved);
      Assert.False(pending.IsCompleted);
    } finally {
      gate.SetResult();
      await Task.WhenAll(held).WaitAsync(TestTimeout);
    }
    Assert.Equal("second", (await pending.WaitAsync(TestTimeout)).Text);
  }
}
