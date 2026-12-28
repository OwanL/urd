import type { ProviderConnection } from "../../ProviderConnection.ts";
import { recordConnection, removeConnection } from "./ProviderConnectionRecords.ts";
import { openCodeGoPreset } from "../../OpenCodeGo.ts";
import { providerHostname } from "./ProviderConnectionPresentation.ts";
import type { RunProviderCommand } from "../ProviderSettingsCommand.ts";
import type {
  Confirmation,
  ProviderSettingsClient,
  ProviderSettingsSnapshot,
} from "../ProviderSettingsTypes.ts";

type ConnectionState = Pick<
  ProviderSettingsSnapshot,
  | "connections"
  | "drafts"
  | "reviewedConnections"
  | "add"
  | "selectedId"
  | "modelSettings"
  | "modelDrafts"
>;

// Applies connection commands through the controller's admission and publication boundaries.
export function connectionCommands(
  client: Pick<
    ProviderSettingsClient,
    | "createChatGpt"
    | "createGitHubCopilot"
    | "createOpenCodeGo"
    | "createOpenAI"
    | "createCustom"
    | "updateCustom"
    | "remove"
    | "disconnect"
  >,
  command: RunProviderCommand,
  snapshot: () => ConnectionState,
  publish: (update: Partial<ConnectionState> & { confirmation?: Confirmation }) => void,
  forgetStatus: (connection: ProviderConnection, kind: Confirmation["kind"]) => void,
) {
  async function create(created: (connection: ProviderConnection) => boolean): Promise<void> {
    const { choice, ...draft } = snapshot().add;
    await command(
      "add",
      () => {
        if (choice === "chatGpt") return client.createChatGpt("api.openai.com");
        if (choice === "gitHubCopilot") return client.createGitHubCopilot("GitHub Copilot");
        if (choice === "openCodeGo") return client.createOpenCodeGo("OpenCode Go");
        if (choice === "openAI") return client.createOpenAI("api.openai.com");
        if (choice === "openCodeGoApiKey") return client.createCustom(openCodeGoPreset);
        return client.createCustom({
          ...draft,
          name: choice === "ollama" ? "Ollama" : providerHostname(draft.endpoint),
        });
      },
      (connection) => {
        publish(recordConnection(snapshot(), connection));
        if (snapshot().selectedId === null) publish({ selectedId: connection.id });
      },
      { afterSuccess: created },
    );
  }

  async function save(connection: ProviderConnection): Promise<void> {
    const expected = snapshot().reviewedConnections[connection.id] ?? connection;
    if (expected.route !== "custom") return;
    const draft = snapshot().drafts[connection.id];
    if (!draft) return;
    const name =
      expected.name === providerHostname(expected.endpoint)
        ? providerHostname(draft.endpoint)
        : draft.name;
    const settings = { ...draft, name };
    const bindingChanged =
      settings.endpoint !== expected.endpoint ||
      settings.api !== expected.api ||
      settings.authentication !== expected.authentication;
    if (bindingChanged) {
      publish({ confirmation: { kind: "binding", connection: expected, settings } });
      return;
    }
    await command(
      "save",
      () => client.updateCustom(expected.id, expected, settings),
      (updated) => publish(recordConnection(snapshot(), updated)),
      { connectionId: expected.id },
    );
  }

  async function confirm({ connection, kind, settings }: Confirmation): Promise<void> {
    const { id } = connection;
    if (kind === "binding" && settings) {
      await command(
        "changeBinding",
        () => client.updateCustom(id, connection, settings),
        (updated) => {
          publish(recordConnection(snapshot(), updated));
          forgetStatus(connection, kind);
        },
        { connectionId: id },
      );
    } else if (kind === "remove") {
      await command(
        "remove",
        () => client.remove(id),
        () => {
          const connections = snapshot().connections.filter((item) => item.id !== id);
          forgetStatus(connection, kind);
          publish(removeConnection(snapshot(), id, connections));
        },
      );
    } else if (kind === "disconnect") {
      await command(
        "disconnect",
        () => client.disconnect(id),
        (result) => {
          forgetStatus(connection, kind);
          return result;
        },
      );
    }
  }

  return { create, save, confirm };
}
