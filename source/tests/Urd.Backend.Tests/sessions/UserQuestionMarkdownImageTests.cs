using System.Text.Json;
using Microsoft.Extensions.AI;
using SkiaSharp;
using Urd.Backend.Tests.Support;
using Urd.Core.MarkdownRendering;
using Urd.Core.Sessions;
using Xunit;
using static Urd.Backend.Tests.Support.ScriptedResponses;
using static Urd.Backend.Tests.Support.TestAsync;

namespace Urd.Backend.Tests.Sessions;

public sealed class UserQuestionMarkdownImageTests {
  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task OnlyPendingContextHasAnImageAndItExpiresOnAnswerOrCancellation(bool answer) {
    await using var fixture = new ExecutionFixture(new ScriptedChatClient(Complete), withWorkspace: true);
    var session = fixture.Session;
    string path = Path.Combine(session.WorkingDirectory!, "question.png");
    byte[] png = CreatePng();
    await File.WriteAllBytesAsync(path, png);
    const string image = "![available](question.png)";
    const string context = image + " ![missing](missing.png) ![external](https://example.invalid/a.png)";
    string key = Assert.Single(MarkdownParser.ReadImageTargets(image)).Key;
    using var cancellation = new CancellationTokenSource(TestTimeout);
    var published = Signal();
    Task<string> ask = session.AskUserAsync(image, context, [image], false, cancellation.Token, () => published.TrySetResult());
    try {
      await published.Task.WaitAsync(TestTimeout);
      PendingUserQuestion question = Assert.Single(await session.ReadUserQuestionsAsync());
      Assert.DoesNotContain(question.QuestionMarkdown!.SelectMany(block => block.Values),
          value => value.Kind == MarkdownValueKind.ImageKey);
      Assert.DoesNotContain(Assert.Single(question.AnswersMarkdown)!.SelectMany(block => block.Values),
          value => value.Kind == MarkdownValueKind.ImageKey);
      Assert.Contains(question.ContextMarkdown!.SelectMany(block => block.Values),
          value => value.Kind == MarkdownValueKind.ImageKey && value.Text == key);
      var descriptor = Assert.Single(question.ContextImages);
      Assert.Equal(new PendingUserQuestionImage(key, png.Length, 8, 6), descriptor);
      string input = JsonSerializer.Serialize(new { question = image, context, choices = new[] { image } });
      var history = AskUserMarkdown.FromInput(input, question.Id, CancellationToken.None);
      Assert.DoesNotContain(history!.Context!.SelectMany(block => block.Values), value => value.Kind == MarkdownValueKind.ImageKey);

      File.Delete(path);
      var captured = Assert.IsType<DataContent>(await session.ReadUserQuestionImageAsync(question.Id, key));
      Assert.Equal(png, captured.Data.ToArray());
      Assert.Null(await session.ReadUserQuestionImageAsync(Guid.NewGuid(), key));
      Assert.Null(await session.ReadUserQuestionImageAsync(question.Id, "question.png"));
      if (answer) {
        Assert.True(await session.AnswerUserQuestionAsync(question.Id, "yes"));
        Assert.Equal("yes", await ask.WaitAsync(TestTimeout));
      } else {
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ask.WaitAsync(TestTimeout));
      }
      Assert.Null(await session.ReadUserQuestionImageAsync(question.Id, key));
    } finally {
      await cancellation.CancelAsync();
      await ((Task)ask).WaitAsync(TestTimeout).ConfigureAwait(
          ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
    }
  }

  [Fact]
  public async Task FailedContextPreviewSkipsImageCapture() {
    await using var fixture = new ExecutionFixture(new ScriptedChatClient(Complete), withWorkspace: true);
    var session = fixture.Session;
    await File.WriteAllBytesAsync(Path.Combine(session.WorkingDirectory!, "question.png"), CreatePng());
    // Within the tool's input limit, but too many Markdown nodes for a preview.
    string context = "![image](question.png)\n\n" + string.Concat(Enumerable.Repeat("* a\n", 1900));
    Assert.Single(MarkdownParser.ReadImageTargets(context));
    using var cancellation = new CancellationTokenSource(TestTimeout);
    var published = Signal();
    Task ask = session.AskUserAsync("Question?", context, [], false, cancellation.Token, () => published.TrySetResult());
    try {
      await published.Task.WaitAsync(TestTimeout);
      var question = Assert.Single(await session.ReadUserQuestionsAsync());
      Assert.Null(question.ContextMarkdown);
      Assert.Empty(question.ContextImages);
    } finally {
      await cancellation.CancelAsync();
      await ask.WaitAsync(TestTimeout).ConfigureAwait(
          ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
    }
  }

  private static byte[] CreatePng() {
    using var bitmap = new SKBitmap(8, 6);
    using var image = SKImage.FromBitmap(bitmap);
    using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
    return encoded.ToArray();
  }
}
