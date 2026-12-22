import type { McpSettingsClient } from "../../src/mcp/McpClient.ts";
import { McpSettingsController } from "../../src/mcp/McpSettingsController.ts";
import type { McpOperation, McpServer } from "../../src/mcp/McpServer.ts";

export const savedServer: McpServer = {
  id: "one",
  name: "Work",
  url: "https://mcp.example/v1",
  authentication: "automatic",
  tools: ["search"],
};

export const connecting: McpOperation = {
  state: "connecting",
  authorizationUrl: null,
  message: null,
};

export { deferred, flush } from "../support/Deferred.ts";

function unsupported(operation: keyof McpSettingsClient) {
  return async () => {
    throw new Error(`Unexpected McpClient operation: ${operation}`);
  };
}

export function setup(overrides: Partial<McpSettingsClient> = {}) {
  const client: McpSettingsClient = {
    list: async () => [savedServer],
    connect: unsupported("connect"),
    reconnect: unsupported("reconnect"),
    getOperation: unsupported("getOperation"),
    cancelOperation: unsupported("cancelOperation"),
    remove: unsupported("remove"),
    ...overrides,
  };
  const state = new McpSettingsController(client);
  let notifications = 0;
  state.subscribe(() => notifications++);
  return { client, state, notifications: () => notifications };
}
