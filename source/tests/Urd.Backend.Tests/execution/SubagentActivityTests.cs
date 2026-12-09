using System.Text.Json;
using Microsoft.Extensions.AI;
using Urd.Core.Execution;
using Urd.Core.Sessions;
using Urd.Core.ToolCallDisplay;
using Xunit;

namespace Urd.Backend.Tests.Execution;

public sealed class SubagentActivityTests {
  [Fact]
  public void ObservesOnlyActualOutputAndRestoresRetractedResponse() {
    var activity = new SubagentActivity();
    Assert.Null(activity.Read());
    activity.ObserveTool("browser");
    activity.BeginResponse();
    activity.Observe(new() { Contents = [new TextReasoningContent("thought"), new TextReasoningContent("") { ProtectedData = "opaque" }] });
    Assert.Equal(new SubagentActivityValue("reasoning", "thought"), activity.Read());
    activity.Observe(new() { Contents = [new TextContent("answer"), new TextContent(" continued")] });
    Assert.Equal(new SubagentActivityValue("text", "answer continued"), activity.Read());
    activity.Observe(new() { Contents = [new TextReasoningContent(" ")] });
    Assert.Equal(new SubagentActivityValue("text", "answer continued"), activity.Read());
    activity.RetractResponse();
    Assert.Equal(new SubagentActivityValue("lastTool", "browser", "browser"), activity.Read());
  }

  [Theory]
  [InlineData("subagent")]
  [InlineData("subagent_silent")]
  public void NestedToolLabelsExposeOnlyTheTaskNotTheBucket(string name) {
    var call = new LlmToolCall("call", name, JsonSerializer.SerializeToElement(new {
      bucket = "secret-bucket", task = "Inspect the orbit", includeUserInput = true
    }));
    ToolCallLabel label = SubagentActivity.CreateToolLabel(call, "/work");

    Assert.Equal("Inspect the orbit", label.Detail);
    Assert.DoesNotContain("secret-bucket", JsonSerializer.Serialize(label), StringComparison.Ordinal);
    Assert.Null(label.Path);

    var withoutBucket = new LlmToolCall("call", name, JsonSerializer.SerializeToElement(new { task = "Inspect the orbit" }));
    Assert.Equal("Inspect the orbit", SubagentActivity.CreateToolLabel(withoutBucket, "/work").Detail);

    var longTask = new LlmToolCall("call", name, JsonSerializer.SerializeToElement(new {
      bucket = "secret-bucket", task = new string('x', 10000)
    }));
    ToolCallLabel truncated = SubagentActivity.CreateToolLabel(longTask, "/work");
    Assert.NotNull(truncated.Detail);
    Assert.StartsWith(new string('x', 20), truncated.Detail, StringComparison.Ordinal);
    Assert.DoesNotContain("secret-bucket", JsonSerializer.Serialize(truncated), StringComparison.Ordinal);
    Assert.Null(truncated.Path);

    var withoutTask = new LlmToolCall("call", name, JsonSerializer.SerializeToElement(new { bucket = "secret-bucket" }));
    ToolCallLabel fallback = SubagentActivity.CreateToolLabel(withoutTask, "/work");
    Assert.Null(fallback.Detail);
    Assert.DoesNotContain("secret-bucket", JsonSerializer.Serialize(fallback), StringComparison.Ordinal);
  }

  [Fact]
  public void WireValuesUseExactKindsAndBoundText() {
    var activity = new SubagentActivity();
    activity.BeginResponse();
    activity.Observe(new() { Contents = [new TextContent(new string('x', 10000))] });
    var observed = activity.Read()!;
    Assert.Equal(240, observed.Text.Length);
    using var json = JsonDocument.Parse(JsonSerializer.Serialize(observed, JsonSerializerOptions.Web));
    Assert.Equal("text", json.RootElement.GetProperty("kind").GetString());
    Assert.Equal(observed.Text, json.RootElement.GetProperty("text").GetString());
    var unicode = new SubagentActivity();
    unicode.BeginResponse();
    unicode.Observe(new() { Contents = [new TextContent(new string('x', 239) + "😀")] });
    Assert.Equal(239, unicode.Read()!.Text.Length);
  }
}
