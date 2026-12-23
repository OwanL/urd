import assert from "node:assert/strict";
import test from "node:test";
import {
  matchesConnection,
  providerHostname,
} from "../../../../src/providers/settings/connections/ProviderConnectionPresentation.ts";
import { connection, flush, setup } from "../ProviderSettingsFixtures.ts";

void test("generic custom connections default to their hostname and keep explicit names on save", async () => {
  assert.equal(
    providerHostname("https://user:secret@API.Example:443/v1/?key=value"),
    "api.example",
  );
  assert.equal(providerHostname("http://localhost:1234/v1/"), "localhost");
  assert.equal(providerHostname("not a URL"), "");
  const custom = { ...connection, route: "custom", authentication: "apiKey" } as const;
  const names: string[] = [];
  const { state } = setup({
    list: async () => [custom],
    createChatGpt: async (name) => {
      names.push(name);
      return connection;
    },
    createOpenAI: async (name) => {
      names.push(name);
      return connection;
    },
    createCustom: async (settings) => {
      names.push(settings.name);
      return { ...custom, ...settings };
    },
    updateCustom: async (_id, _expected, settings) => {
      names.push(settings.name);
      return { ...custom, ...settings };
    },
  });
  state.setActivity(true, true);
  await flush();
  assert.equal(state.snapshot.connections[0]?.name, "Work");
  await state.create();
  state.chooseProvider("openAI");
  await state.create();
  state.chooseProvider("custom");
  state.editAdd({ endpoint: "https://custom.example:1234/v1/" });
  await state.create();
  assert.equal(state.snapshot.connections[0]?.name, "Work");
  await state.save(custom);
  assert.deepEqual(names, ["api.openai.com", "api.openai.com", "custom.example", "Work"]);
  state.setActivity(false, false);
});

void test("provider search matches details but omits secrets", () => {
  assert.equal(matchesConnection(connection, "CHATGPT"), true);
  assert.equal(matchesConnection(connection, "provider.example"), true);
  assert.equal(matchesConnection(connection, "secret"), false);
});
