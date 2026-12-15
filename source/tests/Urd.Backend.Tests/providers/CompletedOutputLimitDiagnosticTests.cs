using System.Text.Json;
using Microsoft.Extensions.AI;
using Urd.Backend.Tests.Support;
using Urd.Core.Providers;
using Xunit;
using static Urd.Backend.Tests.Support.ProviderModelStreams;

#pragma warning disable MEAI001

namespace Urd.Backend.Tests.Providers;

public sealed class CompletedOutputLimitDiagnosticTests {
  private const string privateContent = "private-output-sentinel";

  [Fact]
  public async Task ManyReasoningItemsAtSixteenMiBCanBeReplayed() {
    // 1024 ASCII items of 16 KiB each, before the storage envelope and array separators.
    string item = ReasoningItem(new string('x', 16 * 1024 - ReasoningItem("").Length));
    string stream = Responses(Enumerable.Repeat(item, 1024).ToArray(), text: "", itemDone: false);
    using var handler = new ScriptedOpenAIHandler(stream);
    using var http = new HttpClient(handler);
    var inference = new OpenAIInferenceClient(http);
    LlmProviderResponse? response = null;
    await foreach (var update in inference.GetStreamingResponseAsync(State(), History(), Options(), default))
      response = LlmProviderContext.GetResponse(update) ?? response;

    Assert.NotNull(response);
    Assert.Equal(1024, LlmProviderContext.Replay(response).Contents.Count);
  }

  [Fact]
  public async Task DuplicateIndexesDoNotTriggerOutputLimitRecovery() {
    string item = ReasoningItem(new string('x', LlmProviderContext.MaximumOutputBytes / 2));
    string stream = Responses([item, item], text: "", terminal: null)
        .Replace("\"output_index\":1", "\"output_index\":0");
    var (error, diagnostic) = await ReadFailure(stream, throwOnDiagnostic: false);
    Assert.Equal("duplicate output item index", error.Reason);
    Assert.Null(diagnostic.CompletedOutputLimit);
    Assert.False(error.HitOutputLimit);
  }

  [Theory]
  [InlineData(true, "output-item-done")]
  [InlineData(false, "response-completed")]
  public async Task CumulativeLimitReportsSizesWithoutContent(bool itemDone, string stage) {
    const int limitBytes = 16 * 1024 * 1024;
    string item = ReasoningItem(privateContent + new string('x', limitBytes / 2));
    var (error, diagnostic) = await ReadFailure(Responses([item, item], text: "", itemDone: itemDone,
        terminal: itemDone ? null : "response.completed"));
    Assert.Equal(ProviderFailure.InvalidProviderResponse, error.Failure);
    var limit = Assert.IsType<CompletedOutputLimit>(diagnostic.CompletedOutputLimit);
    Assert.Equal(error.OutputLimit, limit);
    Assert.NotNull(error.OutputRecoveryId);
    Assert.Equal(error.OutputRecoveryId, diagnostic.RecoveryId);
    Assert.Null(diagnostic.Recovery);
    Assert.Equal(stage, limit.Stage);
    Assert.Equal("reasoning", limit.ItemKind);
    Assert.Equal(1, limit.ItemIndex);
    Assert.True(limit.ItemBytes < limit.LimitBytes);
    Assert.Equal(2L * limit.ItemBytes, limit.CumulativeBytes);
    Assert.True(limit.CumulativeBytes > limit.LimitBytes);
    Assert.Equal(limitBytes, limit.LimitBytes);
    Assert.Contains("exceeded 16 MiB", error.Message, StringComparison.Ordinal);
    Assert.DoesNotContain(privateContent, error.Message, StringComparison.Ordinal);
    Assert.DoesNotContain(privateContent, JsonSerializer.Serialize(diagnostic), StringComparison.Ordinal);
  }

  private static string ReasoningItem(string encryptedContent) => JsonSerializer.Serialize(new {
    type = "reasoning", id = "rs_fixture", encrypted_content = encryptedContent, summary = Array.Empty<object>()
  });

  private static async Task<(ProviderOperationException Error, ProviderDiagnostic Diagnostic)> ReadFailure(string stream,
      bool throwOnDiagnostic = true) {
    using var handler = new ScriptedOpenAIHandler(stream);
    using var http = new HttpClient(handler);
    List<ProviderDiagnostic> diagnostics = [];
    var inference = new OpenAIInferenceClient(http, diagnose: diagnostic => {
      diagnostics.Add(diagnostic);
      if (throwOnDiagnostic) throw new InvalidOperationException("broken observer");
    });

    var error = await Assert.ThrowsAsync<ProviderOperationException>(async () => {
      await foreach (var _ in inference.GetStreamingResponseAsync(State(), History(), Options(), default)) { /* Drain the provider stream. */ }
    });

    Assert.Null(error.InnerException);
    return (error, Assert.Single(diagnostics));
  }

  private static ProviderState State() => new(
      new(Guid.NewGuid(), "Fixture", ProviderRoute.Custom, LlmApi.OpenAIResponses,
          new Uri("https://fixture.invalid/prefix/v1"), AuthenticationMethod.None),
      7, 2, null, null, false, null);
  private static ChatMessage[] History() => [new(ChatRole.User, "hello")];
  private static ChatOptions Options() => new() { ModelId = "fixture-model" };
}

#pragma warning restore MEAI001
