import assert from "node:assert/strict";
import test from "node:test";
import { PreferencesClient } from "../../preferences/PreferencesClient.ts";
import { createPreferenceStore } from "../../preferences/usePreferences.ts";
import { startHttpServer } from "../support/HttpTestServer.ts";
import { stubPageEvents } from "../support/PageEvents.ts";

void test("unmount cancels a deferred preference refresh without losing the save", async (t) => {
  stubPageEvents(t);
  const server = await startHttpServer((_, response) => {
    response.writeHead(200, { "Content-Type": "application/json" });
    response.end(JSON.stringify({ workingDirectory: "/saved" }));
  });
  t.after(() => server.close());
  const store = createPreferenceStore(new PreferencesClient(server.origin), () => {});
  const unmount = store.mount();
  const saved = store.snapshot().saveWorkingDirectory("/saved");
  window.dispatchEvent(new Event("focus"));
  unmount();
  assert.ok(await saved);
  assert.equal(store.snapshot().loading, false);
  assert.deepEqual(
    server.requests.map(({ method }) => method),
    ["POST"],
  );
});

void test("a bucket conflict reloads once without replaying or falling back to replacement", async (t) => {
  stubPageEvents(t);
  const a = { connectionId: "one", modelId: "a" };
  const b = { connectionId: "two", modelId: "b" };
  const server = await startHttpServer(({ method }, response) => {
    response.writeHead(method === "GET" ? 200 : 409, { "Content-Type": "application/json" });
    response.end(JSON.stringify({ modelChoices: { small: [a, b] } }));
  });
  t.after(() => server.close());
  const store = createPreferenceStore(new PreferencesClient(server.origin), () => {});
  const state = store.snapshot();
  const saving = state.saveBucketModels("small", [a], [{ ...a, reasoningEffort: "medium" }]);
  assert.ok(state.saveBlocks("execute"));
  assert.equal(await saving, false);
  await t.waitFor(() => assert.ok(store.snapshot().loaded));
  assert.deepEqual(store.snapshot().preferences?.modelChoices.small, [a, b]);
  assert.match(store.snapshot().errorFor("modelBucket:small") ?? "", /changed elsewhere/);
  assert.deepEqual(
    server.requests.map(({ method, url }) => `${method} ${url}`),
    ["POST /api/preferences/model-bucket/edit", "GET /api/preferences"],
  );
});

void test("a failed unrelated save does not discard a pending preference refresh", async (t) => {
  stubPageEvents(t);
  const server = await startHttpServer(({ method }, response) => {
    if (method === "POST") return response.writeHead(503).end();
    if (server.requests.length === 1) return;
    response.writeHead(200, { "Content-Type": "application/json" });
    response.end(JSON.stringify({ workingDirectory: "/peer" }));
  });
  t.after(() => server.close());
  const store = createPreferenceStore(new PreferencesClient(server.origin), () => {});
  const first = store.snapshot().refresh();
  await t.waitFor(() => assert.equal(server.requests.length, 1));
  assert.equal(await store.snapshot().saveUiPreference("alwaysAnimate", true), false);
  await first;
  await t.waitFor(() => assert.ok(!store.snapshot().loading));
  assert.equal(store.snapshot().preferences?.workingDirectory, "/peer");
  assert.ok(store.snapshot().errorFor("ui:alwaysAnimate"));
});

void test("peer changes refresh defaults; simultaneous focus and settings reads coalesce", async (t) => {
  stubPageEvents(t);
  let directory = "/one";
  let providers: string[] | null = null;
  const server = await startHttpServer(({ url }, response) => {
    if (url.endsWith("working-directory")) directory = "/two";
    if (url.endsWith("subagent-providers")) providers = ["one"];
    response.writeHead(200, { "Content-Type": "application/json" });
    response.end(
      JSON.stringify({ workingDirectory: directory, subagentProviderConnectionIds: providers }),
    );
  });
  t.after(() => server.close());
  const client = new PreferencesClient(server.origin);
  const editor = createPreferenceStore(client, () => {});
  const peer = createPreferenceStore(client, () => {});
  const closeEditor = editor.mount();
  const closePeer = peer.mount();
  try {
    await t.waitFor(() => assert.ok(editor.snapshot().loaded && peer.snapshot().loaded));
    const saving = editor.snapshot().saveWorkingDirectory("/two");
    assert.ok(editor.snapshot().saveBlocks("prepare"));
    assert.ok(await saving);
    await t.waitFor(() => assert.equal(peer.snapshot().preferences?.workingDirectory, "/two"));
    assert.ok(await editor.snapshot().saveSubagentProviders(["one"]));
    await t.waitFor(() =>
      assert.deepEqual(peer.snapshot().preferences?.subagentProviderConnectionIds, ["one"]),
    );
    directory = "/three";
    const before = server.requests.length;
    void editor.snapshot().refresh();
    window.dispatchEvent(new Event("focus"));
    document.dispatchEvent(new Event("visibilitychange"));
    await t.waitFor(() => assert.equal(peer.snapshot().preferences?.workingDirectory, "/three"));
    await t.waitFor(() => assert.equal(editor.snapshot().preferences?.workingDirectory, "/three"));
    assert.equal(server.requests.length - before, 2);
  } finally {
    closeEditor();
    closePeer();
  }
});
