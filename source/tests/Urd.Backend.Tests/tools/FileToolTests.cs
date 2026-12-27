using System.Text;
using System.Text.Json;
using Urd.Core.Tools;
using Xunit;
using static Urd.Backend.Tests.Support.TestAsync;

namespace Urd.Backend.Tests.Tools;

public sealed class FileToolTests : IDisposable {
  private readonly string directory = Directory.CreateTempSubdirectory("urd-file-tools-").FullName;
  private readonly FileMutationQueue files = new();

  [Fact]
  public async Task FileFlowCreatesParentsAndEditsOriginalRegionsWithoutRewritingUntouchedBytes() {
    string path = "nested/flow.txt";
    const string original = "\uFEFFα\r\nbeta\nlast\r\n";
    var write = await Run(new WriteTool(files), new { path, content = original });
    Assert.False(write.IsError, write.Text);
    Assert.Equal($"Wrote {Encoding.UTF8.GetByteCount(original)} bytes.", write.Text);
    var edit = await Run(new EditTool(files), new {
      path,
      edits = new[] {
        new { oldText = "α\n", newText = "first\ninserted\n" },
        new { oldText = "beta", newText = "α" }
      }
    });
    Assert.False(edit.IsError, edit.Text);
    Assert.Equal("Replaced 2 blocks.", edit.Text);
    byte[] expected = Encoding.UTF8.GetBytes("\uFEFFfirst\r\ninserted\r\nα\nlast\r\n");
    Assert.Equal(expected, await File.ReadAllBytesAsync(Path.Combine(directory, path)));
    Assert.Equal(Encoding.UTF8.GetString(expected), (await Run(new ReadTool(files), new { path })).Text);
    var outside = await Run(new WriteTool(files), new { path = "../outside.txt", content = "allowed" }, workingDirectory: Path.Combine(directory, "nested"));
    Assert.False(outside.IsError, outside.Text);
    Assert.Equal("allowed", await File.ReadAllTextAsync(Path.Combine(directory, "outside.txt")));
  }

  [Fact]
  public async Task MutationReceiptsUseCorrectSingularAndPluralWithoutPaths() {
    var singleByte = await Run(new WriteTool(files), new { path = "single.txt", content = "a" });
    Assert.Equal("Wrote 1 byte.", singleByte.Text);
    var multipleBytes = await Run(new WriteTool(files), new { path = "multiple.txt", content = "é" });
    Assert.Equal("Wrote 2 bytes.", multipleBytes.Text);

    string path = Path.Combine(directory, "blocks.txt");
    await File.WriteAllTextAsync(path, "one\ntwo\nthree");
    var singleBlock = await Run(new EditTool(files), new {
      path,
      edits = new[] { new { oldText = "one", newText = "first" } }
    });
    Assert.Equal("Replaced 1 block.", singleBlock.Text);
    var multipleBlocks = await Run(new EditTool(files), new {
      path,
      edits = new[] {
        new { oldText = "first", newText = "1" },
        new { oldText = "two", newText = "2" },
        new { oldText = "three", newText = "3" }
      }
    });
    Assert.Equal("Replaced 3 blocks.", multipleBlocks.Text);
  }

  [Fact]
  public async Task LfOnlyEditsPreserveBomUntouchedBytesAndSortedReplacementOrder() {
    string path = Path.Combine(directory, "lf-only.txt");
    byte[] original = Encoding.UTF8.GetBytes("\uFEFFα\nbeta\nomega\n");
    await File.WriteAllBytesAsync(path, original);
    var result = await Run(new EditTool(files), new {
      path,
      edits = new[] {
        new { oldText = "omega", newText = "tail\r\nrow" },
        new { oldText = "α", newText = "first\r\nsecond" }
      }
    });
    Assert.False(result.IsError, result.Text);
    Assert.Equal(Encoding.UTF8.GetBytes("\uFEFFfirst\nsecond\nbeta\ntail\nrow\n"), await File.ReadAllBytesAsync(path));
  }

  [Fact]
  public async Task EditsOnCrLfBoundariesPreserveAdjacentLineEndings() {
    string path = Path.Combine(directory, "mixed.txt");
    await File.WriteAllTextAsync(path, "one\r\ntwo\nthree\r\n\r\nfour");
    var result = await Run(new EditTool(files), new {
      path,
      edits = new[] {
        new { oldText = "one", newText = "first" },
        new { oldText = "\n\nfour", newText = "\nlast" }
      }
    });
    Assert.False(result.IsError, result.Text);
    Assert.Equal("first\r\ntwo\nthree\r\nlast", await File.ReadAllTextAsync(path));
  }

  [Fact]
  public async Task LargeWritePreservesExactUtf8ContentAndByteCount() {
    string path = Path.Combine(directory, "large-write.txt");
    string content = new string('a', 65_535) + "🧠é\r\n";
    int expectedByteCount = Encoding.UTF8.GetByteCount(content);
    var result = await Run(new WriteTool(files), new { path, content });
    Assert.False(result.IsError, result.Text);
    Assert.Contains(expectedByteCount.ToString(System.Globalization.CultureInfo.InvariantCulture), result.Text, StringComparison.Ordinal);
    Assert.Equal(Encoding.UTF8.GetBytes(content), await File.ReadAllBytesAsync(path));
  }

  [Fact]
  public async Task UnixFileFlowResolvesSymlinkedPaths() {
    if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
      return;
    Directory.CreateDirectory(Path.Combine(directory, "actual"));
    Directory.CreateSymbolicLink(Path.Combine(directory, "link"), "actual");
    File.CreateSymbolicLink(Path.Combine(directory, "actual", "alias.txt"), "target.txt");
    var write = await Run(new WriteTool(files), new { path = "link/alias.txt", content = "before" });
    Assert.False(write.IsError, write.Text);
    Assert.Equal("before", await File.ReadAllTextAsync(Path.Combine(directory, "actual", "target.txt")));
    var edit = await Run(new EditTool(files), new {
      path = "actual/target.txt", edits = new[] { new { oldText = "before", newText = "after" } }
    });
    Assert.False(edit.IsError, edit.Text);
    Assert.Equal("after", (await Run(new ReadTool(files), new { path = "link/alias.txt" })).Text);
    if (!OperatingSystem.IsLinux())
      return;
    var distinct = await Run(new WriteTool(files), new { path = "actual/Target.txt", content = "distinct" });
    Assert.False(distinct.IsError, distinct.Text);
    Assert.Equal("after", await File.ReadAllTextAsync(Path.Combine(directory, "actual", "target.txt")));
    Assert.Equal("distinct", await File.ReadAllTextAsync(Path.Combine(directory, "actual", "Target.txt")));
  }

  [Fact]
  public void WindowsOpenedFilePathResolvesLongUnicodePaths() {
    if (!OperatingSystem.IsWindowsVersionAtLeast(10))
      return;
    string part = new('x', 180);
    string folder = Directory.CreateDirectory(Path.Combine(directory, part, part, part)).FullName;
    string path = Path.Combine(folder, "α.txt");
    using var file = File.Create(path);
    Assert.Equal(path, OpenedFilePath.Resolve(file.SafeFileHandle), ignoreCase: true);
  }

  [Fact]
  public void UnixOpenedFilePathIdentifiesOpenedTarget() {
    if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
      return;
    string target = Path.Combine(directory, "target.txt");
    string alias = Path.Combine(directory, "alias.txt");
    File.WriteAllText(target, "content");
    File.CreateSymbolicLink(alias, "target.txt");
    using var input = File.OpenRead(alias);
    Assert.Equal(ToolPaths.Resolve(target, directory), OpenedFilePath.Resolve(input.SafeFileHandle));
  }

  [Theory]
  [InlineData(false, "")]
  [InlineData(true, "Edit 2 of 2: ")]
  public async Task AmbiguousEditReportsFirstTwoMatchingLines(bool batch, string prefix) {
    string path = Path.Combine(directory, "ambiguous.txt");
    byte[] original = Encoding.UTF8.GetBytes("header\r\ntarget\r\nmiddle\r\ntarget\r\ntarget\r\n");
    await File.WriteAllBytesAsync(path, original);
    var ambiguous = new { oldText = "target", newText = "replacement" };
    var edits = batch ? new[] { new { oldText = "header", newText = "changed" }, ambiguous } : [ambiguous];
    var result = await Run(new EditTool(files), new { path, edits });
    Assert.True(result.IsError, result.Text);
    Assert.Equal($"edit failed: {prefix}oldText matches more than once (first matches: lines 2 and 4). "
        + "Include more surrounding text. No changes were written.", result.Text);
    Assert.Equal(original, await File.ReadAllBytesAsync(path));
  }

  [Theory]
  [InlineData("null", "Expected an object.")]
  [InlineData("{}", "oldText is required.")]
  [InlineData("""{"oldText":"", "newText":"x"}""", "oldText must not be empty.")]
  [InlineData("""{"oldText":"middle", "newText":false}""", "newText must be a string.")]
  [InlineData("""{"oldText":"changed", "newText":"x"}""", "oldText was not found in the original file.")]
  public async Task FailedEditIdentifiesItsPositionWithoutApplyingEarlierEdits(string invalid, string reason) {
    string path = Path.Combine(directory, "batch.txt");
    byte[] original = Encoding.UTF8.GetBytes("first\r\nmiddle\r\nlast\r\n");
    await File.WriteAllBytesAsync(path, original);
    object[] edits = [new { oldText = "last", newText = "changed" }, JsonElement.Parse(invalid),
        new { oldText = "first", newText = "start" }];
    var result = await Run(new EditTool(files), new { path, edits });
    Assert.True(result.IsError, result.Text);
    Assert.StartsWith($"edit failed: Edit 2 of 3: {reason} No changes were written.", result.Text, StringComparison.Ordinal);
    Assert.Equal(original, await File.ReadAllBytesAsync(path));
  }

  [Fact]
  public async Task OverlapReportsBothInputPositionsAfterSortingByFileOffset() {
    string path = Path.Combine(directory, "overlap.txt");
    byte[] original = Encoding.UTF8.GetBytes("first\r\nmiddle\r\nlast\r\n");
    await File.WriteAllBytesAsync(path, original);
    var result = await Run(new EditTool(files), new {
      path,
      edits = new[] {
        new { oldText = "ddle", newText = "one" },
        new { oldText = "first", newText = "two" },
        new { oldText = "middle\nlast", newText = "three" }
      }
    });
    Assert.True(result.IsError, result.Text);
    Assert.Contains("Edits 1 and 3 overlap in the original file.", result.Text, StringComparison.Ordinal);
    Assert.Contains("No changes were written.", result.Text, StringComparison.Ordinal);
    Assert.Equal(original, await File.ReadAllBytesAsync(path));
  }

  [Fact]
  public async Task InvalidEditBatchesAndInvalidUtf8LeaveOriginalBytesUntouched() {
    string path = Path.Combine(directory, "invalid.txt");
    byte[] original = Encoding.UTF8.GetBytes("ababa\r\nunique\n");
    var batches = new[] {
      new[] { new { oldText = "aba", newText = "ambiguous overlapping occurrences" } },
      new[] { new { oldText = "ababa", newText = "one" }, new { oldText = "baba", newText = "overlap" } },
      new[] { new { oldText = "unique", newText = "changed" }, new { oldText = "changed", newText = "not in original" } },
      new[] { new { oldText = "", newText = "empty target" } }
    };
    foreach (var edits in batches) {
      await File.WriteAllBytesAsync(path, original);
      var result = await Run(new EditTool(files), new { path, edits });
      Assert.True(result.IsError, result.Text);
      Assert.Equal(original, await File.ReadAllBytesAsync(path));
    }
    byte[] invalid = [0x61, 0xC3, 0x28];
    await File.WriteAllBytesAsync(path, invalid);
    var rejected = await Run(new EditTool(files), new { path, edits = new[] { new { oldText = "a", newText = "b" } } });
    Assert.True(rejected.IsError);
    Assert.Contains("not valid UTF-8", rejected.Text, StringComparison.Ordinal);
    Assert.Equal(invalid, await File.ReadAllBytesAsync(path));
  }

  [Fact]
  public async Task ReadPagesRespectLineAndUtf8ByteLimitsAndExplainContinuation() {
    string path = Path.Combine(directory, "pages.txt");
    await File.WriteAllTextAsync(path, string.Join("\n", Enumerable.Range(1, 2003)));
    var tool = new ReadTool(files);
    var first = await Run(tool, new { path });
    Assert.False(first.IsError, first.Text);
    Assert.StartsWith("1\n2\n", first.Text, StringComparison.Ordinal);
    int nextLine = first.Details!.Value.GetProperty("nextOffset").GetInt32();
    Assert.EndsWith($"[lines 1-{nextLine - 1} of 2003; offset={nextLine}]", first.Text, StringComparison.Ordinal);
    Assert.InRange(first.Text.Split('\n').Length, 1998, 2000);
    Assert.Equal(string.Join('\n', Enumerable.Range(nextLine, 2004 - nextLine)), (await Run(tool, new { path, offset = nextLine })).Text);
    Assert.EndsWith("[2000 more lines; offset=4]",
        (await Run(tool, new { path, offset = 2, limit = 2 })).Text, StringComparison.Ordinal);
    Assert.True((await Run(tool, new { path, offset = 2004 })).IsError);
    Assert.True((await Run(tool, new { path, limit = 0 })).IsError);

    string unicodeLine = new('é', 1000);
    await File.WriteAllTextAsync(path, string.Join('\n', Enumerable.Repeat(unicodeLine, 30)));
    var bytes = await Run(tool, new { path });
    Assert.EndsWith("[lines 1-25 of 30; 50KB limit; offset=26]", bytes.Text, StringComparison.Ordinal);
    int next = bytes.Details!.Value.GetProperty("nextOffset").GetInt32();
    string page = bytes.Text.Split("\n\n[", StringSplitOptions.None)[0];
    Assert.True(Encoding.UTF8.GetByteCount(page) <= 50 * 1024);
    Assert.Equal(25, page.Split('\n').Length);
    Assert.Equal(26, next);
    Assert.Equal(string.Join('\n', Enumerable.Repeat(unicodeLine, 5)), (await Run(tool, new { path, offset = next })).Text);
    await File.WriteAllTextAsync(path, new string('a', 50 * 1024 + 1));
    Assert.Contains("Use bash", (await Run(tool, new { path })).Text, StringComparison.Ordinal);
    await File.WriteAllTextAsync(path, "");
    Assert.Equal("", (await Run(tool, new { path })).Text);
    await File.WriteAllTextAsync(path, "one\r\ntwo\n");
    Assert.Equal("one\r\ntwo\n", (await Run(tool, new { path })).Text);
    Assert.Equal("", (await Run(tool, new { path, offset = 3 })).Text);
  }

  [Fact]
  public async Task MissingArgumentsReportTheRequiredName() {
    var write = await Run(new WriteTool(files), new { path = Path.Combine(directory, "x.txt") });
    Assert.True(write.IsError, write.Text);
    Assert.Equal("write failed: content is required.", write.Text);
    var read = await Run(new ReadTool(files), new { });
    Assert.True(read.IsError, read.Text);
    Assert.Equal("read failed: path is required.", read.Text);
  }

  [Theory]
  [InlineData("read")]
  [InlineData("write")]
  [InlineData("edit")]
  public async Task FileCallCancelledInThePathQueueAcknowledgesItsOwner(string name) {
    const string path = "held.txt";
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    Task first = files.RunMutationAsync(Path.Combine(directory, path), async _ => {
      await release.Task;
      return true;
    }, CancellationToken.None);
    try {
      AgentTool tool = name switch {
        "read" => new ReadTool(files),
        "write" => new WriteTool(files),
        _ => new EditTool(files)
      };
      using var cancellation = new CancellationTokenSource();
      Task<ToolOutput> call = Run(tool, new { path, content = "next", edits = new[] { new { oldText = "x", newText = "y" } } },
          cancellation: cancellation.Token);
      Assert.False(call.IsCompleted);
      await cancellation.CancelAsync();
      ToolOutput output = await call.WaitAsync(TestTimeout);
      Assert.True(output.IsError);
      Assert.True(output.CancellationObserved);
      Assert.False(File.Exists(Path.Combine(directory, path)));
    } finally {
      release.TrySetResult();
      await first.WaitAsync(TestTimeout);
    }
  }

  private Task<ToolOutput> Run(AgentTool tool, object arguments,
      string? workingDirectory = null, CancellationToken cancellation = default) =>
    tool.RunAsync(JsonSerializer.SerializeToElement(arguments),
      new ToolContext(workingDirectory ?? directory, Guid.NewGuid(), "file-test", ModelAcceptsImages: true, _ => { }), cancellation);

  public void Dispose() => Directory.Delete(directory, recursive: true);
}
