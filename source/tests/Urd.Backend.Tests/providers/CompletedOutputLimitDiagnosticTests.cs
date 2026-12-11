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

  [Theory]
  [InlineData(true, "output-item-done")]
  [InlineData(false, "response-completed")]
  public async Task CumulativeLimitReportsSizesWithoutContent(bool itemDone, string stage) {
    string item = ReasoningItem(privateContent + new string('x', LlmProviderContext.MaximumBytes / 2));
    var (error, diagnostic) = await ReadFailure(Responses([item, item], text: "", itemDone: itemDone));
    Assert.Equal(ProviderFailure.InvalidProviderResponse, error.Failure);
    var limit = Assert.IsType<CompletedOutputLimit>(diagnostic.CompletedOutputLimit);
    Assert.Equal(error.OutputLimit, limit);
    Assert.Equal(stage, limit.Stage);
    Assert.Equal("reasoning", limit.ItemKind);
    Assert.Equal(1, limit.ItemIndex);
    Assert.True(limit.ItemBytes < limit.LimitBytes);
    Assert.Equal(2L * limit.ItemBytes, limit.CumulativeBytes);
    Assert.True(limit.CumulativeBytes > limit.LimitBytes);
    Assert.Equal(LlmProviderContext.MaximumBytes, limit.LimitBytes);
    Assert.DoesNotContain(privateContent, error.Message, StringComparison.Ordinal);
    Assert.DoesNotContain(privateContent, JsonSerializer.Serialize(diagnostic), StringComparison.Ordinal);
  }

  private static string ReasoningItem(string encryptedContent) => JsonSerializer.Serialize(new {
    type = "reasoning", id = "rs_fixture", encrypted_content = encryptedContent, summary = Array.Empty<object>()
  });

  private static async Task<(ProviderOperationException Error, ProviderDiagnostic Diagnostic)> ReadFailure(string stream) {
    using var handler = new ScriptedOpenAIHandler(stream);
    using var http = new HttpClient(handler);
    List<ProviderDiagnostic> diagnostics = [];
    var inference = new OpenAIInferenceClient(http, diagnose: diagnostics.Add);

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
