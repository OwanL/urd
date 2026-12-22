import assert from "node:assert/strict";
import test from "node:test";
import { RequestError } from "../../../src/http/RequestError.ts";
import type { ProviderConnection } from "../../../src/providers/ProviderConnection.ts";
import { connection, setup } from "./ProviderSettingsFixtures.ts";

void test("profile refresh updates saved providers without replacing an edited draft", async () => {
  let saved = connection;
  const { state } = setup({ list: async () => [saved] });
  state.setActivity(true, true);
  await state.refresh();
  state.edit(connection.id, { name: "Unsaved name" });

  saved = { ...connection, name: "Changed by CLI", endpoint: "https://cli.example/v1" };
  await state.refresh();

  assert.equal(state.snapshot.connections[0]?.name, "Changed by CLI");
  assert.equal(state.snapshot.drafts[connection.id]?.name, "Unsaved name");
  assert.equal(state.snapshot.drafts[connection.id]?.endpoint, connection.endpoint);
  assert.deepEqual(state.snapshot.reviewedConnections[connection.id], connection);
  state.dispose();
});

void test("profile refresh adopts the latest connection when its draft is untouched", async (t) => {
  const custom: ProviderConnection = {
    ...connection,
    route: "custom",
    authentication: "apiKey",
  };
  let saved = custom;
  const { state } = setup({ list: async () => [saved] });
  t.after(() => state.dispose());
  state.setActivity(true, true);
  await state.refresh();

  saved = { ...custom, name: "Changed by CLI", endpoint: "https://cli.example/v1" };
  await state.refresh();

  assert.deepEqual(state.snapshot.drafts[custom.id], {
    name: saved.name,
    endpoint: saved.endpoint,
    api: saved.api,
    authentication: saved.authentication,
  });
  assert.deepEqual(state.snapshot.reviewedConnections[custom.id], saved);
});

void test("immediate custom saves send the reviewed connection as their expected value", async (t) => {
  const custom: ProviderConnection = {
    ...connection,
    route: "custom",
    authentication: "apiKey",
  };
  let expected: ProviderConnection | undefined;
  let submittedName: string | undefined;
  const { state } = setup({
    list: async () => [custom],
    updateCustom: async (_id, reviewed, settings) => {
      expected = reviewed;
      submittedName = settings.name;
      return { ...custom, ...settings };
    },
  });
  t.after(() => state.dispose());
  state.setActivity(true, true);
  await state.refresh();
  state.edit(custom.id, { name: "My provider" });
  await state.save(custom);
  assert.deepEqual(expected, custom);
  assert.equal(submittedName, "My provider");
  state.dispose();
});

void test("a reviewed custom binding stays original through refresh and conflict until explicit review", async (t) => {
  const custom: ProviderConnection = {
    ...connection,
    route: "custom",
    authentication: "apiKey",
  };
  let saved = custom;
  const writes: { expected: ProviderConnection; settings: unknown }[] = [];
  const { state } = setup({
    list: async () => [saved],
    updateCustom: async (_id, expected, settings) => {
      writes.push({ expected, settings });
      if (writes.length === 1) throw new RequestError(409, { error: "connectionChanged" });
      saved = { ...expected, ...settings };
      return saved;
    },
  });
  t.after(() => state.dispose());
  state.setActivity(true, true);
  await state.refresh();
  state.edit(custom.id, { endpoint: "https://my-edit.example/v1/" });
  await state.save(custom);
  assert.deepEqual(state.snapshot.confirmation?.connection, custom);

  const external: ProviderConnection = {
    ...custom,
    name: "External edit",
    endpoint: "https://external.example/v1/",
  };
  saved = external;
  await state.refresh();
  assert.equal(state.snapshot.drafts[custom.id]?.endpoint, "https://my-edit.example/v1/");
  assert.deepEqual(state.snapshot.reviewedConnections[custom.id], custom);
  assert.deepEqual(state.snapshot.confirmation?.connection, custom);

  await state.confirm();
  assert.deepEqual(writes[0]?.expected, custom);
  assert.deepEqual(state.snapshot.connections[0], external);
  assert.equal(state.snapshot.drafts[custom.id]?.endpoint, "https://my-edit.example/v1/");
  assert.deepEqual(state.snapshot.reviewedConnections[custom.id], custom);
  assert.deepEqual(state.snapshot.notice, {
    operation: "changeBinding",
    outcome: "conflict",
    connectionId: custom.id,
  });

  state.reviewConnection(custom.id);
  assert.deepEqual(state.snapshot.reviewedConnections[custom.id], external);
  assert.equal(state.snapshot.drafts[custom.id]?.endpoint, "https://my-edit.example/v1/");
  await state.save(external);
  assert.deepEqual(state.snapshot.confirmation?.connection, external);
  await state.confirm();
  assert.deepEqual(writes[1]?.expected, external);
  assert.deepEqual(writes[1]?.settings, {
    name: custom.name,
    endpoint: "https://my-edit.example/v1/",
    api: custom.api,
    authentication: custom.authentication,
  });
  assert.equal(state.snapshot.confirmation, null);
  assert.equal(state.snapshot.notice?.outcome, "succeeded");
  state.dispose();
});
