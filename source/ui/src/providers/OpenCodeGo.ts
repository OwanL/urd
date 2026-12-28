import type { CustomProviderSettings } from "./ProviderConnection.ts";

export const openCodeGoPreset: CustomProviderSettings = Object.freeze({
  name: "OpenCode Go",
  endpoint: "https://opencode.ai/inference/go/openai/v1/",
  api: "openAIChatCompletions",
  authentication: "apiKey",
});

export function isOpenCodeGo(value: unknown): boolean {
  if (!value || typeof value !== "object") return false;
  const connection = value as Record<string, unknown>;
  return (
    connection.endpoint === openCodeGoPreset.endpoint &&
    connection.api === openCodeGoPreset.api &&
    ((connection.route === "custom" && connection.authentication === "apiKey") ||
      (connection.route === "openCodeGo" && connection.authentication === "oAuth"))
  );
}
