import assert from "node:assert/strict";
import test from "node:test";
import { RequestError } from "../../../src/http/RequestError.ts";
import { ProviderCatalogDiscovery } from "../../../src/providers/models/ProviderCatalogDiscovery.ts";
import type { ProviderModelCatalog } from "../../../src/providers/ProviderModels.ts";
import { deferred, emptyCatalog } from "../settings/ProviderSettingsFixtures.ts";

void test("a new grant can discover after the retired request settles, without publishing its stale catalog", async () => {
  const saved = { ...emptyCatalog, refreshedAt: "2026-11-28T01:00:00Z" };
  const old = deferred<ProviderModelCatalog>();
  const replacement = deferred<ProviderModelCatalog>();
  let requests = 0;
  const discovery = new ProviderCatalogDiscovery(
    () => (++requests === 1 ? old : replacement).promise,
  );
  const published: ProviderModelCatalog[] = [];
  discovery.subscribe((_id, _state, catalog) => {
    if (catalog) published.push(catalog);
  });
  const stale = discovery.ensure("one");
  await Promise.resolve();
  discovery.invalidate("one");
  const current = discovery.ensure("one");
  const duplicate = discovery.ensure("one");
  assert.equal(requests, 1);
  assert.equal(discovery.get("one")?.phase, "refreshing");
  old.resolve({ ...saved, refreshedAt: "2026-11-01T00:00:00Z" });
  assert.equal(await stale, false);
  replacement.resolve(saved);
  assert.deepEqual(await Promise.all([current, duplicate]), [true, true]);
  assert.deepEqual(published, [saved]);
  assert.equal(requests, 2);
});

void test("duplicate conflicts and unconfirmed acknowledgements do not expose a retry", async () => {
  const failures = [
    new RequestError(409, { error: "catalogRefreshInProgress" }),
    new TypeError("offline"),
  ];
  let requests = 0;
  const discovery = new ProviderCatalogDiscovery(async () => {
    const failure = failures[requests++];
    if (failure) throw failure;
    return { ...emptyCatalog, connectionId: "three" };
  });
  for (const [id, phase] of [
    ["one", "alreadyRunning"],
    ["two", "uncertain"],
    ["three", "uncertain"],
  ] as const) {
    assert.equal(await discovery.ensure(id), false);
    assert.equal(discovery.get(id)?.phase, phase);
    assert.equal(await discovery.retry(id), false);
    assert.equal(await discovery.ensure(id), false);
  }
  assert.equal(requests, 3);
});

void test("a local refresh timeout is a confirmed failure and can be retried", async () => {
  let requests = 0;
  const discovery = new ProviderCatalogDiscovery(async () => {
    if (++requests === 1) throw new RequestError(504, null);
    return { ...emptyCatalog, refreshedAt: "2026-11-28T01:00:00Z" };
  });
  assert.equal(await discovery.ensure("one"), false);
  assert.equal(discovery.get("one")?.phase, "failed");
  assert.equal(await discovery.retry("one"), true);
  assert.equal(requests, 2);
});

void test("OpenCode Go sign-in uses the server-refreshed catalog without starting a second refresh", async () => {
  let requests = 0;
  const discovery = new ProviderCatalogDiscovery(async () => {
    requests++;
    return {
      ...emptyCatalog,
      connectionId: "go",
      refreshedAt: "2026-11-28T01:00:00Z",
    };
  });
  discovery.observeServerRefreshedSignIn({
    id: "attempt",
    connectionId: "go",
    status: "pending",
    authorizationUrl: "https://opencode.ai/console",
    userCode: "ABCD-EFGH",
    expiresAt: "2026-11-28T02:00:00Z",
    error: null,
  });
  assert.equal(await discovery.ensure("go"), false);
  assert.equal(requests, 0);

  discovery.observeServerRefreshedSignIn({
    id: "attempt",
    connectionId: "go",
    status: "completed",
    authorizationUrl: null,
    userCode: null,
    catalogRefreshFailed: false,
    expiresAt: "2026-11-28T02:00:00Z",
    error: null,
  });
  assert.equal(discovery.get("go")?.phase, "succeeded");
  assert.equal(await discovery.ensure("go"), true);
  assert.equal(requests, 0);
});

void test("no-auth disconnect suppresses discovery until the binding changes", async () => {
  let requests = 0;
  const discovery = new ProviderCatalogDiscovery(async () => {
    requests++;
    return { ...emptyCatalog, refreshedAt: "2026-11-28T01:00:00Z" };
  });
  discovery.suppress("one");
  assert.equal(await discovery.ensure("one"), false);
  discovery.invalidate("one");
  assert.equal(await discovery.ensure("one"), true);
  assert.equal(requests, 1);
});
