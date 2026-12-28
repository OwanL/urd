import type { CustomProviderSettings, ProviderConnection } from "./ProviderConnection.ts";

export const openCodeGoPreset: CustomProviderSettings = Object.freeze({
  name: "OpenCode Go",
  endpoint: "https://opencode.ai/inference/go/openai/v1/",
  api: "openAIChatCompletions",
  authentication: "apiKey",
});

export function isOpenCodeGo(connection: ProviderConnection): boolean {
  return (
    connection.route === "custom" &&
    connection.endpoint === openCodeGoPreset.endpoint &&
    connection.api === openCodeGoPreset.api &&
    connection.authentication === openCodeGoPreset.authentication
  );
}
