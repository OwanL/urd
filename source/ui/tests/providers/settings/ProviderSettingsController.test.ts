import assert from "node:assert/strict";
import test from "node:test";
import type { ProviderConnection } from "../../../src/providers/ProviderConnection.ts";
import type { ProviderCredentialStatus } from "../../../src/providers/ProviderCredentials.ts";
import type { ProviderSignIn } from "../../../src/providers/ProviderSignIn.ts";
import { providerLabel } from "../../../src/providers/ProviderLabel.ts";
import {
  connection,
  credential,
  deferred,
  flush,
  pending,
  setup,
} from "./ProviderSettingsFixtures.ts";

void test("closing preserves a dispatched command and guards it across reopen; keys are cleared", async () => {
  const result = deferred<ProviderCredentialStatus>();
  let calls = 0;
  const { state, notifications } = setup({
    setApiKey: () => {
      calls++;
      return result.promise;
    },
  });
  state.setActivity(true, true);
  await flush();
  state.setApiKey("synthetic-secret");
  const command = state.replaceApiKey(connection);
  assert.equal(state.snapshot.apiKey, "");
  assert.equal(state.snapshot.pending, "replaceApiKey");
  state.setActivity(false, true);
  state.setActivity(true, true);
  state.setApiKey("other-synthetic-secret");
  await state.replaceApiKey(connection);
  assert.equal(calls, 1);
  state.setActivity(false, true);
  assert.equal(state.snapshot.apiKey, "");
  result.resolve({ ...credential, hasCredentials: true, requiresSignIn: false });
  await command;
  assert.equal(state.snapshot.pending, null);
  assert.equal(state.snapshot.credentials.one?.hasCredentials, true);
  assert.equal(notifications(), 1);
});

void test("lost acknowledgement auto-reads but still requires explicit permission for new commands", async () => {
  let creates = 0;
  const { state, notifications } = setup({
    createChatGpt: async () => {
      creates++;
      throw new TypeError("response lost");
    },
  });
  state.setActivity(true, true);
  await flush();
  state.select(null);
  await state.create();
  assert.equal(state.snapshot.uncertain, true);
  assert.equal(state.snapshot.connectionsReloadedAfterUncertainty, true);
  assert.equal(notifications(), 1);
  await state.create();
  assert.equal(creates, 1);
  assert.equal(state.snapshot.uncertain, true);
  assert.deepEqual(state.snapshot.notice, {
    operation: "add",
    outcome: "uncertain",
  });
  state.allowNewCommands();
  assert.equal(state.snapshot.uncertain, false);
  assert.equal(creates, 1);
  state.setActivity(false, false);
});

void test("explicit ChatGPT creation starts one sign-in and retains its authorization link", async () => {
  let starts = 0;
  let created = false;
  const { state } = setup({
    list: async () => (created ? [connection] : []),
    createChatGpt: async () => {
      created = true;
      return connection;
    },
    beginSignIn: async (id) => {
      starts++;
      assert.equal(id, connection.id);
      return pending;
    },
  });
  state.setActivity(true, true);
  await flush();
  state.select(null);
  await state.createAndSignIn();
  assert.equal(starts, 1);
  assert.equal(state.snapshot.signIns.one?.authorizationUrl, pending.authorizationUrl);
  state.dispose();
});

void test("Ollama creates a named, keyless Chat Completions connection with an editable endpoint", async (t) => {
  const endpoint = "http://ollama.example:8080/v1";
  const ready: string[] = [];
  let saved: ProviderConnection | undefined;
  const { state } = setup(
    {
      list: async () => (saved ? [saved] : []),
      createCustom: async (settings) => {
        saved = { id: "ollama", route: "custom", ...settings };
        return saved;
      },
    },
    async (id) => {
      ready.push(id);
      return false;
    },
  );
  t.after(() => state.dispose());
  state.setActivity(true, true);
  await flush();
  state.chooseProvider("ollama");
  assert.deepEqual(state.snapshot.add, {
    choice: "ollama",
    endpoint: "http://127.0.0.1:11434/v1",
    api: "openAIChatCompletions",
    authentication: "none",
  });
  assert.equal(saved, undefined);
  state.editAdd({ endpoint });
  state.chooseProvider("custom");
  assert.deepEqual(state.snapshot.add, {
    choice: "custom",
    endpoint: "",
    api: "openAIResponses",
    authentication: "apiKey",
  });
  state.chooseProvider("ollama");
  await state.create();
  const created = state.snapshot.connections[0]!;
  assert.deepEqual(created, {
    id: "ollama",
    route: "custom",
    name: "Ollama",
    endpoint,
    api: "openAIChatCompletions",
    authentication: "none",
  });
  assert.equal(providerLabel(created), "Ollama");
  assert.deepEqual(ready, [created.id]);
});

void test("ordinary creation does not start sign-in", async () => {
  let starts = 0;
  const { state } = setup({
    list: async () => [],
    createChatGpt: async () => connection,
    beginSignIn: async () => {
      starts++;
      return pending;
    },
  });
  state.setActivity(true, true);
  await flush();
  state.select(null);
  await state.create();
  assert.equal(starts, 0);
  state.setActivity(false, false);
});

void test("explicit creation never starts sign-in after leaving, changing selection, or uncertainty", async () => {
  for (const exit of ["close", "back", "hidden", "uncertain"] as const) {
    const result = deferred<ProviderConnection>();
    let starts = 0;
    const { state } = setup({
      list: async () => [],
      createChatGpt: () => result.promise,
      beginSignIn: async () => {
        starts++;
        return pending;
      },
    });
    state.setActivity(true, true);
    await flush();
    state.select(null);
    const creating = state.createAndSignIn();
    if (exit === "close") {
      state.setActivity(false, false);
      state.setActivity(true, true);
    }
    if (exit === "back") {
      state.select("other");
      state.select(null);
    }
    if (exit === "hidden") {
      state.setActivity(true, false);
      state.setActivity(true, true);
    }
    if (exit === "uncertain") result.reject(new TypeError("response lost"));
    else result.resolve(connection);
    await creating;
    assert.equal(starts, 0, exit);
    state.setActivity(false, false);
  }
});

void test("explicit creation ignores other routes and existing connection ids", async () => {
  let creates = 0;
  let starts = 0;
  const { state } = setup({
    createChatGpt: async () => {
      creates++;
      return connection;
    },
    beginSignIn: async () => {
      starts++;
      return pending;
    },
  });
  state.setActivity(true, true);
  await flush();
  state.select(null);
  state.chooseProvider("openAI");
  await state.createAndSignIn();
  assert.equal(creates, 0);
  state.chooseProvider("chatGpt");
  await state.createAndSignIn();
  assert.equal(creates, 1);
  assert.equal(starts, 0);
  state.setActivity(false, false);
});

void test("a failed individual status read or list read retains records and other readable statuses", async () => {
  const second = { ...connection, id: "two", name: "Other" };
  const { state, client } = setup({
    list: async () => [connection, second],
    getCredentials: async (id) => {
      if (id === "one") throw new TypeError("offline");
      return { ...credential, connectionId: id };
    },
  });
  state.setActivity(true, true);
  await flush();
  assert.equal(state.snapshot.connections.length, 2);
  assert.equal(state.snapshot.credentials.two?.connectionId, "two");
  assert.ok(state.snapshot.errors["credentials:one"]);
  client.list = async () => {
    throw new TypeError("offline");
  };
  await state.read();
  assert.equal(state.snapshot.connections.length, 2);
  assert.ok(state.snapshot.errors.connections);
  state.setActivity(false, false);
});

void test("polling is visible-only, non-overlapping, terminal-bounded, and rereads credentials", async (context) => {
  context.mock.timers.enable({ apis: ["setTimeout"] });
  let statusReads = 0;
  let credentialReads = 0;
  const delayed = deferred<ProviderSignIn>();
  const { state, notifications } = setup({
    beginSignIn: async () => pending,
    getSignIn: async () => {
      statusReads++;
      return statusReads === 1 ? pending : delayed.promise;
    },
    getCredentials: async () => {
      credentialReads++;
      return credential;
    },
  });
  state.setActivity(true, true);
  await flush();
  await state.beginSignIn(connection);
  assert.equal(statusReads, 1);
  state.setActivity(true, false);
  context.mock.timers.tick(20000);
  await flush();
  assert.equal(statusReads, 1);
  state.setActivity(true, true);
  await flush();
  assert.equal(statusReads, 2);
  context.mock.timers.tick(2000);
  await flush();
  assert.equal(statusReads, 2);
  context.mock.timers.tick(20000);
  await flush();
  assert.equal(statusReads, 2);
  const beforeTerminal = credentialReads;
  delayed.resolve({ ...pending, status: "completed", authorizationUrl: null });
  await flush();
  assert.equal(credentialReads, beforeTerminal + 1);
  assert.equal(notifications(), 2);
  context.mock.timers.tick(20000);
  await flush();
  assert.equal(statusReads, 2);
  state.setActivity(false, false);
});

void test("binding edits, disconnect and removal require confirmation", async () => {
  const custom: ProviderConnection = {
    ...connection,
    name: "provider.example",
    route: "custom",
    authentication: "apiKey",
  };
  let updates = 0;
  let disconnects = 0;
  let removes = 0;
  const { state } = setup({
    list: async () => [custom],
    updateCustom: async (_id, expected, settings) => {
      updates++;
      assert.deepEqual(expected, custom);
      assert.equal(settings.name, "new.example");
      return { ...custom, ...settings };
    },
    disconnect: async () => {
      disconnects++;
      return {
        connectionId: "one",
        localCredentialsCleared: true,
        remoteRevocationConfirmed: false,
      };
    },
    remove: async () => {
      removes++;
    },
  });
  state.setActivity(true, true);
  await flush();
  state.edit("one", { endpoint: "https://new.example/v1/" });
  await state.save(custom);
  assert.equal(updates, 0);
  assert.equal(state.snapshot.confirmation?.kind, "binding");
  await state.confirm();
  assert.equal(updates, 1);
  state.requestConfirmation("disconnect", custom);
  assert.equal(disconnects, 0);
  await state.confirm();
  assert.equal(disconnects, 1);
  assert.deepEqual(state.snapshot.notice, {
    operation: "disconnect",
    outcome: "succeeded",
    disconnect: {
      connectionId: "one",
      localCredentialsCleared: true,
      remoteRevocationConfirmed: false,
    },
  });
  state.requestConfirmation("remove", custom);
  assert.equal(removes, 0);
  state.dismissConfirmation();
  assert.equal(removes, 0);
  state.setActivity(false, false);
});

void test("unavailable credentials block destructive and authentication commands", async () => {
  let calls = 0;
  const unavailable = { ...credential, hasCredentials: true, credentialsUnavailable: true };
  let current = credential;
  const { state } = setup({
    getCredentials: async () => current,
    disconnect: async () => {
      calls++;
      throw new Error("unexpected disconnect");
    },
    remove: async () => {
      calls++;
    },
    setApiKey: async () => {
      calls++;
      return credential;
    },
    beginSignIn: async () => {
      calls++;
      return pending;
    },
  });
  state.setActivity(true, true);
  await flush();
  state.requestConfirmation("remove", connection);
  assert.equal(state.snapshot.confirmation?.kind, "remove");
  current = unavailable;
  await state.read();
  await state.confirm();
  assert.equal(calls, 0);
  state.dismissConfirmation();
  state.requestConfirmation("remove", connection);
  assert.equal(state.snapshot.confirmation, null);
  state.requestConfirmation("disconnect", connection);
  assert.equal(state.snapshot.confirmation, null);
  await state.replaceApiKey(connection);
  await state.beginSignIn(connection);
  assert.equal(calls, 0);
  state.dispose();
});
