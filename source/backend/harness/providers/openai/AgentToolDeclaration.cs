using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Urd.Core.Tools;

namespace Urd.Core.Providers;

// Describes Urd-owned tools at the SDK boundary without exposing SDK invocation.
internal static class AgentToolDeclaration {
  internal static bool Matches(AgentTool tool, AIFunctionDeclaration offered) => Matches(Create(tool), offered);

  internal static bool Matches(AIFunctionDeclaration current, AIFunctionDeclaration offered) =>
      offered.Name == current.Name && offered.Description == current.Description
          && offered.JsonSchema.GetRawText() == current.JsonSchema.GetRawText();

  internal static AIFunctionDeclaration Create(AgentTool tool) {
    if (tool.BackgroundOption == BackgroundOption.None)
      return AIFunctionFactory.CreateDeclaration(tool.Name, tool.Description, tool.ParametersSchema);
    return WithBackground(tool.Name, tool.Description, tool.ParametersSchema,
        ignored: tool.BackgroundOption == BackgroundOption.Ignored);
  }

  internal static AIFunctionDeclaration WithBackground(string name, string description, JsonElement parameters,
      bool ignored = false) {
    JsonObject schema = JsonNode.Parse(parameters.GetRawText())!.AsObject();
    JsonObject properties = schema["properties"]?.AsObject() ?? new JsonObject();
    if (schema["properties"] is null)
      schema["properties"] = properties;
    properties.Add("background", new JsonObject {
      ["type"] = "boolean",
      ["description"] = ignored ? "Ignored. This tool always returns its result directly."
          : "Run in the background and deliver the result separately; omitted or false waits for the result."
    });
    return AIFunctionFactory.CreateDeclaration(name, description, JsonSerializer.SerializeToElement(schema));
  }
}
