using Urd.Backend.Tests.Support;
using Urd.Core.MarkdownRendering;
using Urd.Core.Sessions;
using Xunit;

namespace Urd.Backend.Tests.Sessions;

public sealed class PendingQuestionImagesTests {
  private static readonly byte[] png = Convert.FromBase64String(
      "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aXioAAAAASUVORK5CYII=");

  [Fact]
  public void RelativeAndLinkedPathsCannotEscapeTheWorkspaceButExplicitTemporaryImagesWork() {
    using var database = new TemporaryDatabase();
    string directory = Path.GetDirectoryName(database.Path)!;
    string workspace = Directory.CreateDirectory(Path.Combine(directory, "workspace")).FullName;
    string path = Path.Combine(directory, "preview.png");
    File.WriteAllBytes(path, png);
    if (!OperatingSystem.IsWindows()) {
      string alias = Path.Combine(workspace, "alias.png");
      File.CreateSymbolicLink(alias, path);
      // An absolute path inside the workspace must not fall back to the wider temp allowance.
      Assert.Null(MarkdownImageCapture.ForQuestion(alias, workspace, 1024, CancellationToken.None));
    }
    string temporary = Path.Combine(Path.GetTempPath(), Path.GetFileName(directory), "preview.png");
    foreach (string file in new[] { path, temporary }.Distinct(StringComparer.Ordinal)) {
      string absolute = file.Replace('\\', '/').Replace(" ", "%20", StringComparison.Ordinal);
      string context = $"![outside](../preview.png) ![alias](alias.png) ![preview]({absolute}) ![url](https://example.invalid/a.png)";
      using var images = new PendingQuestionImages(new(1024), null);
      var captured = images.Capture(context, workspace, CancellationToken.None);
      Assert.Equal(MarkdownImageTarget.FromDestination(absolute)!.Key, Assert.Single(captured).Key);
    }
  }

  [Fact]
  public void QuestionsShareOnlyTheBytesTheyRetainAndReleaseThemOnDisposal() {
    using var database = new TemporaryDatabase();
    string directory = Path.GetDirectoryName(database.Path)!;
    File.WriteAllBytes(Path.Combine(directory, "a.png"), png);
    File.WriteAllBytes(Path.Combine(directory, "b.png"), png);
    const string context = "![a](a.png) ![a again](a.png) ![b](b.png)";
    var budget = new QuestionImageBudget(3 * png.Length);
    using var second = new PendingQuestionImages(budget, Guid.NewGuid());
    using (var first = new PendingQuestionImages(budget, Guid.NewGuid())) {
      Assert.Equal(2, first.Capture(context, directory, CancellationToken.None).Count);
      Assert.Single(second.Capture(context, directory, CancellationToken.None));
      using var full = new PendingQuestionImages(budget, Guid.NewGuid());
      Assert.Empty(full.Capture(context, directory, CancellationToken.None));
    }
    using var next = new PendingQuestionImages(budget, Guid.NewGuid());
    Assert.Equal(2, next.Capture(context, directory, CancellationToken.None).Count);
  }

  [Fact]
  public void EachQuestionHasIndependentImageCountAndByteLimits() {
    using var database = new TemporaryDatabase();
    string directory = Path.GetDirectoryName(database.Path)!;
    var budget = new QuestionImageBudget(32 * 1024 * 1024);
    string context = string.Join(' ', Enumerable.Range(0, 9).Select(index => $"![{index}]({index}.png)"));
    for (int index = 0; index < 9; index++)
      File.WriteAllBytes(Path.Combine(directory, $"{index}.png"), png);
    using var small = new PendingQuestionImages(budget, null);
    Assert.Equal(8, small.Capture(context, directory, CancellationToken.None).Count);

    for (int index = 0; index < 3; index++) {
      using var file = File.OpenWrite(Path.Combine(directory, $"{index}.png"));
      file.SetLength((index == 0 ? 9 : 8) * 1024 * 1024);
    }
    using var large = new PendingQuestionImages(budget, null);
    var captured = large.Capture(context, directory, CancellationToken.None);
    Assert.Equal(2, captured.Count);
    Assert.Equal(16 * 1024 * 1024, captured.Sum(image => image.ByteLength));
  }
}
