using System.Text.Json;
using Microsoft.Extensions.AI;
using Urd.Backend.Tests.Support;
using Urd.Core.Providers;
using Xunit;
using static Urd.Backend.Tests.Support.OpenAIStreams;
using static Urd.Backend.Tests.Support.ProviderModelStreams;

#pragma warning disable MEAI001

namespace Urd.Backend.Tests.Providers;

public sealed class ResponsesWarningTests {
  private const string annotation = """{"type":"url_citation","url":"https://example.invalid/","title":"source","start_index":0,"end_index":5}""";

  [Fact]
  public async Task NativeOutputMetadataIsRetainedWithoutWarning() {
    string message = Message.Replace("\"annotations\":[]", $"\"annotations\":[{annotation}]", StringComparison.Ordinal);
    using var handler = new ScriptedOpenAIHandler(WithAnnotationEvents([message, Reasoning], [annotation]));
    using var http = new HttpClient(handler);
    List<ChatResponseUpdate> updates = [];
    await foreach (var update in new OpenAIInferenceClient(http).GetStreamingResponseAsync(State(), History(), Options(), default))
      updates.Add(update);

    Assert.All(updates, update => Assert.Null(ProviderResponseWarning.GetWarning(update)));
    var response = Assert.IsType<LlmProviderResponse>(LlmProviderContext.GetResponse(updates[^1]));
    using var retained = JsonDocument.Parse(response.Json);
    JsonElement.ArrayEnumerator items = retained.RootElement.GetProperty("items").EnumerateArray();
    JsonElement[] output = items.ToArray();
    Assert.Equal("https://example.invalid/", output[0].GetProperty("content")[0].GetProperty("annotations")[0].GetProperty("url").GetString());
    Assert.Equal("private-reasoning", output[1].GetProperty("encrypted_content").GetString());
  }

  [Theory]
  [InlineData(annotation, true)]
  [InlineData("null", false)]
  [InlineData("{}", false)]
  [InlineData("""{"type":"url_citation"}""", false)]
  public async Task OnlyPopulatedAnnotationMissingFromReplayWarns(string occurrence, bool populated) {
    using var handler = new ScriptedOpenAIHandler(WithAnnotationEvents([Message], [occurrence, occurrence]));
    using var http = new HttpClient(handler);
    List<ChatResponseUpdate> updates = [];
    await foreach (var update in new OpenAIInferenceClient(http).GetStreamingResponseAsync(State(), History(), Options(), default))
      updates.Add(update);

    Assert.All(updates[..^1], update => Assert.Null(ProviderResponseWarning.GetWarning(update)));
    Assert.Equal(populated ? new ProviderResponseWarning(LlmApi.OpenAIResponses, ProviderResponseWarningLocation.ResponsesOutputTextAnnotation) : null,
        ProviderResponseWarning.GetWarning(updates[^1]));
    Assert.Equal(ChatFinishReason.Stop, updates[^1].FinishReason);
    Assert.NotNull(LlmProviderContext.GetResponse(updates[^1]));
  }

  [Fact]
  public async Task InconsistentCompletedOutputIsStillRejected() {
    const string changed = """[{"type":"message","id":"msg_fixture","role":"assistant","status":"completed","content":[{"type":"output_text","text":"changed","annotations":[]}]}]""";
    using var handler = new ScriptedOpenAIHandler(WithAnnotationEvents([Message], [annotation], changed));
    using var http = new HttpClient(handler);
    List<ChatResponseUpdate> updates = [];
    var error = await Assert.ThrowsAsync<ProviderOperationException>(async () => {
      await foreach (var update in new OpenAIInferenceClient(http).GetStreamingResponseAsync(State(), History(), Options(), default))
        updates.Add(update);
    });
    Assert.Equal(ProviderFailure.InvalidProviderResponse, error.Failure);
    Assert.All(updates, update => Assert.Null(LlmProviderContext.GetResponse(update)));
    Assert.All(updates, update => Assert.Null(update.FinishReason));
    Assert.All(updates, update => Assert.Null(ProviderResponseWarning.GetWarning(update)));
  }

  private static string WithAnnotationEvents(string[] items, string[] annotations, string? terminalItems = null) {
    const string annotationEvent = "response.output_text.annotation.added";
    string wire = Responses(items, terminalItems: terminalItems);
    for (int sequence = 2 + items.Length; sequence >= 2; sequence--)
      wire = wire.Replace($"\"sequence_number\":{sequence},", $"\"sequence_number\":{sequence + annotations.Length},", StringComparison.Ordinal);
    string events = string.Concat(annotations.Select((item, index) => Event(annotationEvent, new {
      type = annotationEvent, sequence_number = 2 + index, item_id = "msg_fixture", output_index = 0, content_index = 0,
      annotation_index = index, annotation = JsonSerializer.Deserialize<JsonElement>(item)
    })));
    return wire.Insert(wire.IndexOf("event: response.output_item.done", StringComparison.Ordinal), events);
  }

  private static ProviderState State() => new(
      new(Guid.NewGuid(), "Fixture", ProviderRoute.Custom, LlmApi.OpenAIResponses,
          new Uri("https://fixture.invalid/prefix/v1"), AuthenticationMethod.None),
      7, 2, null, null, false, null);
  private static ChatMessage[] History() => [new(ChatRole.User, "hello")];
  private static ChatOptions Options() => new() { ModelId = "fixture-model" };
}

#pragma warning restore MEAI001
