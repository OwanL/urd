using System.Text.Json;
using Microsoft.Extensions.AI;
using Urd.Core.Execution;
using Urd.Core.Sessions;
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
    Assert.Equal(new SubagentActivityValue("lastTool", "browser"), activity.Read());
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
