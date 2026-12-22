import assert from "node:assert/strict";
import test from "node:test";
import { RequestError } from "../../src/http/RequestError.ts";
import { McpClient } from "../../src/mcp/McpClient.ts";
import { McpSettingsController } from "../../src/mcp/McpSettingsController.ts";
import type { McpOperation } from "../../src/mcp/McpServer.ts";
import { connecting, deferred, flush, savedServer, setup } from "./McpSettingsFixtures.ts";

const emptyForm = { url: "", authentication: "automatic", headerName: "", credential: "" };

for (const command of ["connect", "reconnect"] as const) {
  void test(`${command} refreshes once without retrying an uncertain start`, async (t) => {
    t.mock.timers.enable({ apis: ["setTimeout"] });
    const servers = command === "connect" ? [] : [savedServer];
    const path = command === "connect" ? "/api/mcp-servers" : "/api/mcp-servers/one/reconnect";
    const calls: string[] = [];
    let reply: Response | undefined;
    t.mock.method(globalThis, "fetch", async (url: URL, options: RequestInit) => {
      calls.push(`${options.method} ${url.pathname}`);
      if (options.method === "GET") return Response.json(servers);
      if (!reply) throw new TypeError("response lost");
      return reply;
    });
    for (reply of [
      undefined,
      new Response(null, { status: 502 }),
      new Response(null, { status: 408 }),
      new Response("{", { headers: { "Content-Type": "application/json" } }),
      Response.json({ id: "not-an-id" }),
      Response.json({ id: "00000000-0000-0000-0000-000000000000" }),
    ]) {
      calls.length = 0;
      const state = new McpSettingsController(new McpClient(new URL("https://server.example")));
      state.editForm({ url: savedServer.url, credential: "secret" });
      if (command === "connect") state.connect();
      else state.reconnect(savedServer.id);
      await flush();
      t.mock.timers.tick(10_000);
      await flush();
      assert.deepEqual(calls, [`POST ${path}`, "GET /api/mcp-servers"]);
      assert.deepEqual(state.snapshot.servers, servers);
      assert.match(state.snapshot.error, /unknown/i);
      assert.equal(state.snapshot.busy, false);
      assert.equal(state.snapshot.operationId, null);
      assert.equal(state.snapshot.form.url, savedServer.url);
      assert.equal(state.snapshot.form.credential, "");
      state.dispose();
    }
  });

  void test(`${command} ignores a late acknowledgement or loss after disposal`, async () => {
    for (const accepted of [true, false]) {
      const pending = deferred<{ id: string }>();
      const start = () => pending.promise;
      const { state, notifications } = setup({ connect: start, reconnect: start });
      state.editForm({ url: savedServer.url, credential: "secret" });
      if (command === "connect") state.connect();
      else state.reconnect(savedServer.id);
      state.dispose();
      const before = notifications();
      if (accepted) pending.resolve({ id: "op" });
      else pending.reject(new TypeError("response lost"));
      await flush();
      assert.equal(notifications(), before);
    }
  });
}

void test("a failed server refresh keeps the uncertain start visible", async (t) => {
  const connect = t.mock.fn(() => Promise.reject(new TypeError("response lost")));
  const list = t.mock.fn(() => Promise.reject(new TypeError("offline")));
  const { state } = setup({ connect, list });
  state.editForm({ url: savedServer.url });
  state.connect();
  await flush();
  assert.equal(connect.mock.callCount(), 1);
  assert.equal(list.mock.callCount(), 1);
  assert.match(state.snapshot.error, /unknown/i);
  assert.match(state.snapshot.loadError, /offline/);
});

void test("definite start rejections retain their errors without refreshing", async () => {
  const message = "Authenticated MCP connections are only supported on Windows.";
  const rejections = [
    [new RequestError(400, { error: "Invalid MCP request." }), "Invalid MCP request."],
    [new RequestError(403, null), "Request failed (HTTP 403)."],
    [new RequestError(413, null), "Request failed (HTTP 413)."],
    [new RequestError(415, null), "Request failed (HTTP 415)."],
    [new RequestError(501, { error: message }), message],
    [new RequestError(503, null), "Request failed (HTTP 503)."],
  ] as const;
  let nextRejection = 0;
  let reads = 0;
  const { state } = setup({
    list: async () => {
      reads++;
      return [];
    },
    connect: () => Promise.reject(rejections[nextRejection++]![0]),
    reconnect: () => Promise.reject(new RequestError(404, null)),
  });
  state.editForm({ url: savedServer.url, authentication: "bearerToken", credential: "secret" });
  for (const [, description] of rejections) {
    assert.equal(state.connect(), null);
    await flush();
    assert.equal(state.snapshot.error, `Could not start connection: ${description}`);
    assert.equal(state.snapshot.form.credential, "secret");
    assert.equal(state.snapshot.busy, false);
  }
  state.reconnect(savedServer.id);
  await flush();
  assert.equal(state.snapshot.error, "Could not start connection: Request failed (HTTP 404).");
  assert.equal(state.snapshot.servers, null);
  assert.equal(state.snapshot.form.credential, "secret");
  assert.equal(state.snapshot.busy, false);
  assert.equal(reads, 0);
});

void test("connect validates the form before any request and reports the failing field", async () => {
  const messages = {
    url: "Enter a valid HTTP or HTTPS URL.",
    headerName: "Enter a header name.",
    credential: "Enter a credential.",
  } as const;
  const cases = [
    [{ url: "not a url", authentication: "automatic", headerName: "", credential: "" }, "url"],
    [
      { url: "ftp://mcp.example", authentication: "automatic", headerName: "", credential: "" },
      "url",
    ],
    [
      {
        url: "https://mcp.example",
        authentication: "customHeader",
        headerName: "   ",
        credential: "",
      },
      "headerName",
    ],
    [
      {
        url: "https://mcp.example",
        authentication: "bearerToken",
        headerName: "",
        credential: " ",
      },
      "credential",
    ],
  ] as const;
  for (const [form, problem] of cases) {
    const { state, notifications } = setup();
    state.setActivity(true);
    await flush();
    state.editForm(form);
    assert.equal(state.connect(), problem);
    assert.equal(state.snapshot.error, messages[problem]);
    assert.equal(state.snapshot.busy, false);
    assert.equal(state.snapshot.operationId, null);
    assert.equal(notifications(), 3); // read, form edit, validation error
  }
});

void test("profile refresh updates the server list without replacing the connection draft", async () => {
  let servers = [savedServer];
  const { state } = setup({ list: async () => servers });
  state.setActivity(true);
  await flush();
  state.show("add");
  state.editForm({ url: "https://draft.example/mcp", credential: "draft-secret" });

  servers = [{ ...savedServer, name: "Changed by CLI" }];
  state.refresh();
  await flush();

  assert.equal(state.snapshot.servers?.[0]?.name, "Changed by CLI");
  assert.equal(state.snapshot.screen, "add");
  assert.equal(state.snapshot.form.url, "https://draft.example/mcp");
  assert.equal(state.snapshot.form.credential, "draft-secret");
  state.dispose();
});

void test("profile refresh waits for an MCP write before loading", async () => {
  const removal = deferred<void>();
  let servers = [savedServer];
  let reads = 0;
  const { state } = setup({
    list: async () => {
      reads++;
      return servers;
    },
    remove: () => removal.promise,
  });
  state.setActivity(true);
  await flush();
  assert.equal(reads, 1);

  const command = state.remove(savedServer.id);
  servers = [{ ...savedServer, name: "Changed by CLI" }];
  state.refresh();
  assert.equal(reads, 1);

  removal.resolve();
  await command;
  await flush();

  assert.equal(reads, 2);
  assert.equal(state.snapshot.servers?.[0]?.name, "Changed by CLI");
  state.dispose();
});

void test("starting a connection trims the form on the wire and polls until connected", async (t) => {
  t.mock.timers.enable({ apis: ["setTimeout"] });
  const connect = deferred<{ id: string }>();
  const polls = [deferred<McpOperation>(), deferred<McpOperation>()];
  const requests: unknown[] = [];
  let reads = 0;
  let pollCount = 0;
  const { state } = setup({
    list: async () => {
      reads++;
      return [];
    },
    connect: (request) => {
      requests.push(request);
      return connect.promise;
    },
    getOperation: () => polls[pollCount++]!.promise,
  });
  state.setActivity(true);
  await flush();
  assert.equal(state.snapshot.loadError, "");
  assert.deepEqual(state.snapshot.servers, []);

  state.editForm({
    url: " https://mcp.example/v1 ",
    authentication: "automatic",
    credential: "unused",
  });
  assert.equal(state.connect(), null);
  assert.deepEqual(requests, [
    {
      url: "https://mcp.example/v1",
      authentication: "automatic",
      headerName: null,
      credential: null,
    },
  ]);
  assert.equal(state.snapshot.busy, true);

  connect.resolve({ id: "op" });
  await flush();
  assert.equal(state.snapshot.busy, false);
  assert.equal(state.snapshot.operationId, "op");
  assert.equal(state.snapshot.operation, null);

  await flush(); // status check in flight
  polls[0]!.resolve({
    state: "signIn",
    authorizationUrl: "https://auth.example/authorize",
    message: null,
  });
  await flush();
  assert.deepEqual(state.snapshot.operation, {
    state: "signIn",
    authorizationUrl: "https://auth.example/authorize",
    message: null,
  });

  t.mock.timers.tick(1_000);
  await flush(); // next status check in flight
  polls[1]!.resolve({ state: "connected", authorizationUrl: null, message: null });
  await flush();
  assert.equal(state.snapshot.operationId, null);
  assert.equal(state.snapshot.operation, null);
  assert.equal(state.snapshot.screen, "list");
  assert.deepEqual(state.snapshot.form, emptyForm);
  assert.equal(reads, 2); // the server list reloads after acceptance

  t.mock.timers.tick(1_000);
  await flush();
  assert.equal(reads, 2); // tracking does not continue after acceptance
});

void test("commands are refused while an operation is tracked or while one runs", async () => {
  const calls: string[] = [];
  const firstConnect = deferred<{ id: string }>();
  const secondConnect = deferred<{ id: string }>();
  let connects = 0;
  const { state } = setup({
    connect: () => {
      calls.push("connect");
      return connects++ === 0 ? firstConnect.promise : secondConnect.promise;
    },
    reconnect: () => {
      calls.push("reconnect");
      return Promise.resolve({ id: "next" });
    },
    remove: () => {
      calls.push("remove");
      return Promise.resolve();
    },
    cancelOperation: () => {
      calls.push("cancel");
      return Promise.resolve();
    },
    getOperation: () => deferred<McpOperation>().promise,
  });
  state.setActivity(true);
  await flush();
  state.editForm({ url: "https://mcp.example" });

  assert.equal(state.connect(), null);
  firstConnect.resolve({ id: "op" });
  await flush();
  state.reconnect("two");
  await state.remove("one");
  assert.ok(!calls.includes("reconnect"));
  assert.ok(!calls.includes("remove"));

  await state.cancel();
  assert.deepEqual(calls, ["connect", "cancel"]);
  assert.equal(state.snapshot.operationId, null);

  assert.equal(state.connect(), null);
  assert.equal(state.snapshot.busy, true);
  state.reconnect("three");
  await state.remove("one");
  assert.deepEqual(calls, ["connect", "cancel", "connect"]);
});

void test("a vanished operation keeps a failed record with reload and stops polling", async (t) => {
  t.mock.timers.enable({ apis: ["setTimeout"] });
  const connect = deferred<{ id: string }>();
  const operation = deferred<McpOperation>();
  let polls = 0;
  let reads = 0;
  const { state } = setup({
    list: async () => {
      reads++;
      return [savedServer];
    },
    connect: () => connect.promise,
    getOperation: () => {
      polls++;
      return operation.promise;
    },
  });
  state.setActivity(true);
  await flush();
  assert.equal(reads, 1);
  state.editForm({ url: "https://mcp.example", credential: "secret" });
  assert.equal(state.connect(), null);
  connect.resolve({ id: "op" });
  await flush();
  await flush(); // status check in flight
  operation.reject(new RequestError(404, null));
  await flush();
  assert.deepEqual(state.snapshot.operation, {
    state: "failed",
    authorizationUrl: null,
    message: "Connection operation no longer available. Check the server list.",
  });
  assert.equal(state.snapshot.error, "");
  assert.equal(state.snapshot.form.url, "https://mcp.example"); // the draft survives
  assert.equal(state.snapshot.form.credential, "");
  assert.equal(reads, 2);
  t.mock.timers.tick(1_000);
  await flush();
  assert.equal(polls, 1); // no tracking continues for a vanished operation
});

void test("a failed status check is retried after three seconds", async (t) => {
  t.mock.timers.enable({ apis: ["setTimeout"] });
  let polls = 0;
  const { state } = setup({
    reconnect: async () => ({ id: "op" }),
    getOperation: () => {
      polls++;
      if (polls === 1) return Promise.reject(new TypeError("response lost"));
      return Promise.resolve(connecting);
    },
  });
  state.setActivity(true);
  await flush();
  state.reconnect("one");
  await flush();
  await flush();
  assert.equal(polls, 1);
  assert.equal(state.snapshot.error, "Could not check connection: response lost");
  t.mock.timers.tick(2_999);
  await flush();
  assert.equal(polls, 1);
  t.mock.timers.tick(1);
  await flush();
  assert.equal(polls, 2);
  assert.equal(state.snapshot.error, "");
  assert.deepEqual(state.snapshot.operation, connecting);
});

void test("cancelling while connecting settles acknowledged and vanished operations alike", async (t) => {
  t.mock.timers.enable({ apis: ["setTimeout"] });
  for (const outcome of [null, new RequestError(404, null)] as const) {
    const operation = deferred<McpOperation>();
    let polls = 0;
    let reads = 0;
    let cancels = 0;
    const { state } = setup({
      list: async () => {
        reads++;
        return [savedServer];
      },
      connect: async () => ({ id: "op" }),
      cancelOperation: () => {
        cancels++;
        return outcome === null ? Promise.resolve() : Promise.reject(outcome);
      },
      getOperation: () => {
        polls++;
        return operation.promise;
      },
    });
    state.setActivity(true);
    await flush();
    state.editForm({ url: "https://mcp.example", credential: "secret" });
    assert.equal(state.connect(), null);
    await flush(); // status check in flight
    operation.resolve(connecting);
    await flush();
    assert.equal(polls, 1);

    await state.cancel();
    assert.equal(cancels, 1);
    assert.equal(state.snapshot.operationId, null);
    assert.equal(state.snapshot.form.credential, "");
    assert.equal(reads, 2);
    t.mock.timers.tick(1_000);
    await flush();
    assert.equal(polls, 1); // tracking ends with the cancel
  }
});

void test("an external cancellation stops polling and clears only the credential", async (t) => {
  t.mock.timers.enable({ apis: ["setTimeout"] });
  let polls = 0;
  const { state } = setup({
    connect: async () => ({ id: "op" }),
    getOperation: async () => ({
      ...connecting,
      state: ++polls === 1 ? "cancelling" : "cancelled",
    }),
  });
  state.editForm({ url: savedServer.url, credential: "secret" });
  state.connect();
  await flush();
  assert.equal(state.snapshot.operation?.state, "cancelling");
  t.mock.timers.tick(1000);
  await flush();
  assert.equal(state.snapshot.operationId, null);
  assert.equal(state.snapshot.form.credential, "");
  assert.equal(state.snapshot.form.url, savedServer.url);
  t.mock.timers.tick(3000);
  await flush();
  assert.equal(polls, 2);
});

void test("a reported failure is dismissed without cancelling", async () => {
  let cancels = 0;
  const { state } = setup({
    connect: async () => ({ id: "op" }),
    getOperation: async () => ({
      state: "failed",
      authorizationUrl: null,
      message: "Unable to connect to the MCP server.",
    }),
    cancelOperation: () => {
      cancels++;
      return Promise.resolve();
    },
  });
  state.setActivity(true);
  await flush();
  state.editForm({ url: "https://mcp.example", credential: "secret" });
  assert.equal(state.connect(), null);
  await flush();
  await flush();
  assert.equal(state.snapshot.operation?.state, "failed");
  assert.equal(state.snapshot.form.credential, "secret"); // a failure alone keeps the credential
  await state.cancel();
  assert.equal(cancels, 0);
  assert.equal(state.snapshot.operationId, null);
  assert.equal(state.snapshot.operation, null);
  assert.equal(state.snapshot.form.credential, "");
  assert.equal(state.snapshot.error, "");
});

void test("stop tracking reports the connection status as unknown", async (t) => {
  t.mock.timers.enable({ apis: ["setTimeout"] });
  const operation = deferred<McpOperation>();
  let polls = 0;
  let reads = 0;
  let cancellations = 0;
  const { state } = setup({
    list: async () => {
      reads++;
      return [savedServer];
    },
    connect: async () => ({ id: "op" }),
    cancelOperation: async () => {
      cancellations++;
    },
    getOperation: () => {
      polls++;
      return operation.promise;
    },
  });
  state.setActivity(true);
  await flush();
  state.editForm({ url: "https://mcp.example", credential: "secret" });
  assert.equal(state.connect(), null);
  await flush();
  await flush();
  state.stopTracking();
  assert.equal(state.snapshot.operationId, null);
  assert.equal(state.snapshot.error, "Connection status unknown. Check the server list.");
  assert.equal(state.snapshot.form.credential, "");
  assert.equal(reads, 2);
  assert.equal(cancellations, 0);
  operation.resolve(connecting);
  await flush();
  assert.equal(state.snapshot.operationId, null);
  assert.equal(state.snapshot.error, "Connection status unknown. Check the server list.");
  t.mock.timers.tick(1_000);
  await flush();
  assert.equal(polls, 1); // no further tracking once stopped
  assert.equal(cancellations, 0); // Stop tracking is local; Cancel is a separate command
});

void test("disposing the controller silences subscriptions and late command completions", async () => {
  const cancellation = deferred<void>();
  const poll = deferred<McpOperation>();
  const { state, notifications } = setup({
    connect: async () => ({ id: "op" }),
    cancelOperation: () => cancellation.promise,
    getOperation: () => poll.promise,
  });
  state.editForm({ url: "https://mcp.example" });
  assert.equal(state.connect(), null);
  await flush();
  const pendingCancel = state.cancel();
  const beforeDispose = notifications();
  state.dispose();
  poll.resolve(connecting);
  cancellation.resolve();
  await pendingCancel;
  await flush();
  state.editForm({ url: "https://later.example" });
  state.setActivity(true);
  let lateNotifications = 0;
  const unsubscribe = state.subscribe(() => lateNotifications++);
  state.select("one");
  unsubscribe();

  assert.equal(notifications(), beforeDispose);
  assert.equal(lateNotifications, 0);
});

void test("removing a server returns to the list and reloads after success or failure", async () => {
  for (const outcome of [null, new TypeError("response lost")] as const) {
    let reads = 0;
    const { state } = setup({
      list: async () => {
        reads++;
        return [savedServer];
      },
      remove: () => (outcome === null ? Promise.resolve() : Promise.reject(outcome)),
    });
    state.setActivity(true);
    await flush();
    state.select("one");
    state.show("detail");
    await state.remove("one");
    if (outcome === null) {
      assert.equal(state.snapshot.screen, "list");
      assert.equal(state.snapshot.error, "");
      assert.equal(reads, 2);
    } else {
      assert.equal(state.snapshot.screen, "detail");
      assert.equal(state.snapshot.error, "Could not remove server: response lost");
      assert.equal(reads, 1);
    }
    assert.equal(state.snapshot.busy, false);
  }
});

void test("navigation clears the add draft and any validation error while idle", async () => {
  const { state } = setup();
  state.setActivity(true);
  await flush();
  state.editForm({ url: "not a url" });
  assert.equal(state.connect(), "url");
  state.show("list");
  assert.equal(state.snapshot.error, "");

  state.show("add");
  state.editForm({ url: "https://mcp.example", credential: "secret" });
  state.show("list");
  state.show("add"); // entering the add screen always starts an empty draft
  assert.deepEqual(state.snapshot.form, emptyForm);
});

void test("navigation keeps the draft while a connection command runs", async () => {
  const pending = deferred<{ id: string }>();
  const { state } = setup({ connect: () => pending.promise });
  state.setActivity(true);
  await flush();
  state.editForm({ url: "https://mcp.example", credential: "secret" });
  assert.equal(state.connect(), null);
  assert.equal(state.snapshot.busy, true);
  state.show("list");
  state.show("add");
  assert.deepEqual(state.snapshot.form, {
    url: "https://mcp.example",
    authentication: "automatic",
    headerName: "",
    credential: "secret",
  });
});
