using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Tools;

public sealed class ToolOutputLimitTests {
  [Fact]
  public async Task SharedSpillPreventsPruning() {
    string text = string.Concat(Enumerable.Repeat("same repeated status line\n", 3000));
    ToolOutput result = await ToolOutputLimit.ApplyAsync(new ToolOutput(text, []));
    Assert.NotNull(result.Spill);
    try {
      Assert.Equal(text, await File.ReadAllTextAsync(result.Spill.Path));
      Assert.Same(result, ToolResultPruner.Prune("other", default, result));
      Assert.True(ToolOutputLimit.Fits(result.Text));
    } finally {
      File.Delete(result.Spill.Path);
    }
  }

  [Fact]
  public async Task TailDoesNotTurnAPartialPathIntoAMatch() {
    const string last = "src/actual.cs:20:match";
    string preview = new string('a', ToolOutputLimits.MaxBytes) + "/misleading.cs:19:match\n" + last;
    var input = new ToolOutput(preview, [], Spill: new ToolOutputSpill("saved.txt", Tail: true, PreviewEnd: preview.Length));
    ToolOutput result = await ToolOutputLimit.ApplyAsync(input);
    Assert.Equal($"[Output truncated. Full output: saved.txt]\n{last}", result.Text);
  }

  [Fact]
  public async Task OversizedSingleLineStillShowsAValidUtf8Tail() {
    string preview = string.Concat(Enumerable.Repeat("😃", 15000)) + "end";
    var input = new ToolOutput(preview, [], Spill: new ToolOutputSpill("saved.txt", Tail: true, PreviewEnd: preview.Length));
    ToolOutput result = await ToolOutputLimit.ApplyAsync(input);
    Assert.True(ToolOutputLimit.Fits(result.Text));
    Assert.EndsWith("😃end", result.Text, StringComparison.Ordinal);
    Assert.DoesNotContain('\uFFFD', result.Text);
  }

  [Fact]
  public async Task ExplicitBoundariesPreserveSuffixAndIgnoreMarkerText() {
    string preview = string.Concat(Enumerable.Repeat("line\n", 3000)) + "\n\n[Showing fake marker";
    const string suffix = "\n\nCommand exited with code 2.";
    ToolOutput input = new(preview + "\n\n[discarded notice]" + suffix, [],
      Spill: new ToolOutputSpill("saved.txt", Tail: true, PreviewEnd: preview.Length, Suffix: suffix));
    ToolOutput result = await ToolOutputLimit.ApplyAsync(input);
    Assert.Contains("[Showing fake marker", result.Text, StringComparison.Ordinal);
    Assert.DoesNotContain("[discarded notice]", result.Text, StringComparison.Ordinal);
    Assert.EndsWith(suffix, result.Text, StringComparison.Ordinal);
    Assert.True(ToolOutputLimit.Fits(result.Text));
  }
}
