import assert from "node:assert/strict";
import test, { type TestContext } from "node:test";
import { fileURLToPath } from "node:url";
import { h, render, type ComponentChild } from "preact";
import { act } from "preact/test-utils";
import { createServer } from "vite";
import {
  BuildsClient,
  type BuildEntry,
  type BuildsStatus,
} from "../../src/build-management/BuildsClient.ts";
import type { BuildsState } from "../../src/build-management/useBuilds.ts";
import { RequestError } from "../../src/http/RequestError.ts";
import { startHttpServer } from "../support/HttpTestServer.ts";

const builtAt = "2026-12-11T00:00:00Z";
const current = build("current", { isCurrent: true, isLatest: true });
const candidate = build("candidate", { isLatest: true });
const status: BuildsStatus = {
  supervised: true,
  currentBuildId: current.buildId,
  currentSchemaVersion: 36,
  buildsRoot: "/builds",
  sourceRoot: "/source",
  activeSessions: 0,
  trial: null,
  lastOutcome: null,
  buildJob: {
    state: "idle",
    startedAtUtc: null,
    completedAtUtc: null,
    exitCode: null,
    producedBuildId: null,
    error: null,
    log: "",
  },
  builds: [current],
};
const ready: BuildsStatus = {
  ...status,
  builds: [{ ...current, isLatest: false }, candidate],
};
const runningJob = {
  ...status.buildJob,
  state: "running",
  startedAtUtc: builtAt,
  log: "Building UI assets…\nCompiling Urd.Server…",
} as const;
const switchReceipt = {
  status: "switching",
  targetBuildId: candidate.buildId,
  attemptId: "trial",
} as const;

void test(
  "BuildsClient maps reads and commands to the build API",
  { timeout: 5_000 },
  async (t) => {
    const calls = [
      ["GET", "/api/builds", "", (client: BuildsClient) => client.getStatus(), status],
      [
        "POST",
        "/api/builds/build",
        "{}",
        (client: BuildsClient) => client.startBuild(),
        runningJob,
      ],
      [
        "POST",
        "/api/builds/delete",
        JSON.stringify({ buildId: candidate.buildId }),
        (client: BuildsClient) => client.deleteBuild(candidate.buildId),
        status,
      ],
      [
        "POST",
        "/api/builds/switch",
        JSON.stringify({ buildId: candidate.buildId }),
        (client: BuildsClient) => client.switchBuild(candidate.buildId),
        switchReceipt,
      ],
      [
        "POST",
        "/api/builds/confirm",
        "{}",
        (client: BuildsClient) => client.confirmTrial(),
        status,
      ],
      [
        "POST",
        "/api/builds/rollback",
        "{}",
        (client: BuildsClient) => client.rollbackTrial(),
        { status: "rolling-back", targetBuildId: current.buildId },
      ],
    ] as const;
    const responses = new Map<string, unknown>(calls.map(([, path, , , result]) => [path, result]));
    const server = await startHttpServer((request, response) => {
      const result = responses.get(request.url);
      response.writeHead(result ? 200 : 404, { "Content-Type": "application/json" });
      response.end(JSON.stringify(result ?? null));
    });
    t.after(() => server.close());

    const client = new BuildsClient(server.origin);
    for (const [, , , call, result] of calls) assert.deepEqual(await call(client), result);
    assert.deepEqual(
      server.requests.map(({ method, url, body }) => [method, url, body]),
      calls.map(([method, path, body]) => [method, path, body]),
    );
    for (const { method, headers } of server.requests) {
      assert.equal(headers["x-urd-client"], "browser");
      assert.equal(headers.cookie, undefined);
      if (method === "POST") assert.equal(headers["content-type"], "application/json");
    }
  },
);

void test("BuildsClient preserves rejected command details", { timeout: 5_000 }, async (t) => {
  const problem = { error: "A trial is already active." };
  const server = await startHttpServer((_request, response) => {
    response.writeHead(409, { "Content-Type": "application/json" });
    response.end(JSON.stringify(problem));
  });
  t.after(() => server.close());

  await assert.rejects(new BuildsClient(server.origin).switchBuild("candidate"), (error) => {
    assert.ok(error instanceof RequestError);
    assert.equal(error.status, 409);
    assert.deepEqual(error.responseBody, problem);
    return true;
  });
  assert.equal(server.requests.length, 1, "a rejected command must not be retried");
});

void test("build management UI", { timeout: 10_000 }, async (t) => {
  const { BuildsSettings, BuildBanner, useBuilds } = await loadBuildUi(t);
  installBrowserGlobals(t);

  await t.test("shows the current build once and one switch per alternative", async (t) => {
    const { root, view, buttons, click } = mount(t);
    const switchBuild = t.mock.fn(async (_id: string) => {});
    await view(h(BuildsSettings, { builds: state(ready, { switchBuild }) }));
    assert.deepEqual(
      root.find("strong").map((node) => node.textContent),
      ["current", "candidate"],
    );
    assert.deepEqual(
      buttons()
        .map((b) => b.textContent)
        .filter((text) => /^Switch/.test(text)),
      ["Switch"],
    );
    await click(/^switch$/i);
    assert.deepEqual(
      switchBuild.mock.calls.map((call) => call.arguments),
      [[candidate.buildId]],
    );
    await view(h(BuildsSettings, { builds: state(status) }));
    assert.match(root.textContent, /No other builds available/);
    assert.match(root.textContent, /Latest/);
    assert.equal(root.find("li").length, 0);
  });

  await t.test("delete requires eligibility and confirmation", async (t) => {
    const { root, view, click, buttons } = mount(t);
    const deleteBuild = t.mock.fn(async (_id: string) => {});
    const entries = [
      { ...current, canDelete: true },
      { ...candidate, canDelete: true },
      build("host", { isHost: true, canDelete: true }),
      build("old-backend", {}),
      build("protected", { canDelete: false }),
    ];
    const builds = state({ ...ready, builds: entries }, { deleteBuild });
    await view(h(BuildsSettings, { builds }));
    const deleteButtons = () =>
      buttons().filter((b) => b.attributes.get("aria-label")?.startsWith("Delete build "));
    assert.deepEqual(
      deleteButtons().map((b) => b.attributes.get("aria-label")),
      ["Delete build candidate"],
    );
    await click(/^delete build candidate$/i);
    assert.match(root.textContent, /permanently delete build candidate/i);
    assert.match(root.textContent, /all profiles using this builds folder/i);
    await click(/^cancel$/i);
    assert.equal(deleteBuild.mock.callCount(), 0);
    await click(/^delete build candidate$/i);
    await click(/^delete build$/i);
    assert.deepEqual(
      deleteBuild.mock.calls.map((call) => call.arguments),
      [["candidate"]],
    );
    await view(
      h(BuildsSettings, { builds: state({ ...ready, builds: entries, buildJob: runningJob }) }),
    );
    assert.equal(deleteButtons()[0]?.attributes.get("aria-disabled"), "true");
  });

  await t.test(
    "delete command applies returned status and reports failures without retrying",
    async (t) => {
      const { view } = mount(t);
      let resolveDelete!: (value: BuildsStatus) => void;
      const deleteBuild = t.mock.fn(
        (_id: string) =>
          new Promise<BuildsStatus>((resolve) => {
            resolveDelete = resolve;
          }),
      );
      const client = {
        getStatus: async () => ready,
        startBuild: async () => runningJob,
        deleteBuild,
        switchBuild: async () => switchReceipt,
        confirmTrial: async () => status,
        rollbackTrial: async () => ({
          status: "rolling-back" as const,
          targetBuildId: current.buildId,
        }),
      };
      let builds: BuildsState | undefined;
      function Probe() {
        builds = useBuilds(client);
        return null;
      }
      await view(h(Probe, {}));
      await act(() => builds!.refresh());
      let pending!: Promise<void>;
      await act(() => {
        pending = builds!.deleteBuild(candidate.buildId);
      });
      assert.equal(builds!.busyAction, "deleting");
      await act(async () => {
        resolveDelete(status);
        await pending;
      });
      assert.deepEqual(builds!.status, status);
      assert.equal(builds!.busyAction, null);
      deleteBuild.mock.mockImplementationOnce(async () => {
        throw new Error("Disconnected");
      });
      await act(() => builds!.deleteBuild(candidate.buildId));
      assert.match(builds!.error!, /could not confirm that the build was deleted/i);
      assert.equal(deleteBuild.mock.callCount(), 2);
    },
  );

  await t.test("an unsupervised server has no build controls or ready banner", async (t) => {
    const { root, view, buttons } = mount(t);
    const builds = state({ ...ready, supervised: false, sourceRoot: null });
    await view(h(BuildsSettings, { builds }));
    assert.match(root.textContent, /without the build supervisor/i);
    assert.match(root.textContent, /Host\.ps1 on Windows or Host\.sh/);
    assert.ok(
      !buttons().some(({ textContent }) => /switch|^build from working tree$/i.test(textContent)),
    );
    await view(h(BuildBanner, { builds, onManage: () => {} }));
    assert.equal(root.textContent, "");
  });

  await t.test("a trial shows its countdown and lets the user Keep or Rollback", async (t) => {
    const { root, view, click } = mount(t);
    const confirmTrial = t.mock.fn(async () => {});
    const rollbackTrial = t.mock.fn(async () => {});
    const builds = state(
      {
        ...ready,
        currentBuildId: candidate.buildId,
        trial: {
          attemptId: "trial",
          candidateBuildId: candidate.buildId,
          previousBuildId: current.buildId,
          requestedAtUtc: builtAt,
          startedAtUtc: builtAt,
          readyAtUtc: builtAt,
          deadlineUtc: "2026-12-11T00:01:05Z",
          phase: "awaiting-confirmation",
        },
      },
      { countdownSeconds: 65, confirmTrial, rollbackTrial },
    );
    await view(h(BuildBanner, { builds, onManage: () => {} }));
    assert.match(root.textContent, /trial build: candidate/i);
    assert.equal(
      root.find("span").find((node) => node.attributes.get("role") === "timer")?.textContent,
      "1:05",
    );
    await click(/^keep build$/i);
    await click(/^rollback now$/i);
    assert.equal(confirmTrial.mock.callCount(), 1);
    assert.equal(rollbackTrial.mock.callCount(), 1);
  });

  await t.test("a failed trial reports the rollback reason and its startup log", async (t) => {
    const { root, view } = mount(t);
    const startupLogTail = "Starting candidate\nDatabase could not be opened";
    const builds = state({
      ...ready,
      lastOutcome: {
        attemptId: "trial",
        targetBuildId: candidate.buildId,
        previousBuildId: current.buildId,
        completedAtUtc: builtAt,
        reason: "Trial did not become ready",
        startupLogTail,
        status: "rolled-back",
      },
    });
    await view(h(BuildsSettings, { builds }));
    assert.match(root.textContent, /trial did not become ready/i);
    assert.ok(root.find("pre").some(({ textContent }) => textContent === startupLogTail));
  });

  await t.test(
    "a ready build banner can Switch, Manage, or Dismiss the offered build",
    async (t) => {
      const { root, view, click } = mount(t);
      const switchBuild = t.mock.fn(async (_id: string) => {});
      const dismissReadyBuild = t.mock.fn((_id: string) => {});
      const onManage = t.mock.fn();
      const builds = state(ready, { switchBuild, dismissReadyBuild });
      await view(h(BuildBanner, { builds, onManage }));
      assert.match(root.textContent, /new build ready \(candidate\)/i);
      await click(/^switch$/i);
      assert.deepEqual(
        switchBuild.mock.calls.map(({ arguments: args }) => args),
        [[candidate.buildId]],
      );
      await click(/^manage$/i);
      assert.equal(onManage.mock.callCount(), 1);
      await click(/^dismiss$/i);
      assert.deepEqual(
        dismissReadyBuild.mock.calls.map(({ arguments: args }) => args),
        [[candidate.buildId]],
      );
      await view(
        h(BuildBanner, {
          builds: { ...builds, dismissedReadyBuildId: candidate.buildId },
          onManage,
        }),
      );
      assert.equal(root.textContent, "");
    },
  );

  await t.test("switching with active sessions requires explicit confirmation", async (t) => {
    const { root, view, click } = mount(t);
    const switchBuild = t.mock.fn(async (_id: string) => {});
    const builds = state({ ...ready, activeSessions: 2 }, { switchBuild });
    await view(h(BuildBanner, { builds, onManage: () => {} }));
    await click(/^switch$/i);
    assert.match(root.textContent, /active sessions will be interrupted/i);
    assert.equal(switchBuild.mock.callCount(), 0);
    await click(/^cancel$/i);
    assert.doesNotMatch(root.textContent, /confirm switch/i);
    assert.equal(switchBuild.mock.callCount(), 0);
    await click(/^switch$/i);
    await click(/^confirm switch$/i);
    assert.deepEqual(
      switchBuild.mock.calls.map(({ arguments: args }) => args),
      [[candidate.buildId]],
    );
  });

  await t.test("a schema-incompatible build carries a warning before switching", async (t) => {
    const { root, view, click } = mount(t);
    const switchBuild = t.mock.fn(async (_id: string) => {});
    const incompatible = { ...candidate, schemaVersion: 35, schemaCompatible: false };
    const builds = state({ ...ready, builds: [ready.builds[0]!, incompatible] }, { switchBuild });
    await view(h(BuildsSettings, { builds }));
    assert.match(root.textContent, /older DB schema v35 < v36/i);
    await click(/^switch$/i);
    assert.match(root.textContent, /confirm switch/i);
    assert.equal(switchBuild.mock.callCount(), 0);
  });

  await t.test(
    "building from source shows the running job and replaces its log as it grows",
    async (t) => {
      const { root, view, click } = mount(t);
      const startBuild = t.mock.fn(async () => {});
      await view(h(BuildsSettings, { builds: state(status, { startBuild }) }));
      await click(/^build from working tree$/i);
      assert.equal(startBuild.mock.callCount(), 1);

      const update = (log: string) =>
        view(h(BuildsSettings, { builds: state({ ...status, buildJob: { ...runningJob, log } }) }));
      await update(runningJob.log);
      assert.match(root.textContent, /building/i);
      assert.ok(root.find("pre").some(({ textContent }) => textContent === runningJob.log));
      const updatedLog = `${runningJob.log}\nPackaging…`;
      await update(updatedLog);
      assert.deepEqual(
        root.find("pre").map(({ textContent }) => textContent),
        [updatedLog],
      );
    },
  );

  await t.test(
    "an acknowledged switch waits for the restarted host, then reloads once",
    async (t) => {
      t.mock.timers.enable({ apis: ["setTimeout"] });
      const { root, view, click } = mount(t);
      const reload = t.mock.fn();
      const getStatus = t.mock.fn(async (): Promise<BuildsStatus> => ready);
      getStatus.mock.mockImplementationOnce(async () => {
        throw new TypeError("Disconnected");
      }, 2);
      getStatus.mock.mockImplementationOnce(
        async () => ({ ...ready, currentBuildId: candidate.buildId }),
        3,
      );
      const client = {
        getStatus,
        startBuild: async () => runningJob,
        deleteBuild: async () => status,
        switchBuild: t.mock.fn(async () => switchReceipt),
        confirmTrial: async () => status,
        rollbackTrial: async () => ({
          status: "rolling-back" as const,
          targetBuildId: current.buildId,
        }),
      };
      let builds: BuildsState | undefined;
      function Probe() {
        builds = useBuilds(client, reload);
        return h(BuildBanner, { builds, onManage: () => {} });
      }
      await view(h(Probe, {}));
      await act(() => builds!.refresh());
      assert.equal(builds?.status?.currentBuildId, current.buildId);
      await click(/^switch$/i);
      assert.match(root.textContent, /waiting for Urd to reconnect/i);
      await act(async () => {
        testDocument.visibilityState = "hidden";
        try {
          testDocument.dispatchEvent(new Event("visibilitychange"));
          t.mock.timers.tick(5_000);
          await Promise.resolve();
          assert.equal(getStatus.mock.callCount(), 1, "no hidden polling");
        } finally {
          testDocument.visibilityState = "visible";
        }
      });
      for (let i = 0; i < 3; i++) {
        assert.equal(reload.mock.callCount(), 0);
        await act(async () => {
          if (i === 0) testDocument.dispatchEvent(new Event("visibilitychange"));
          else t.mock.timers.tick(1_000);
          await Promise.resolve();
          assert.equal(getStatus.mock.callCount(), i + 2);
          await builds!.refresh(); // Join the scheduled read once it is in flight.
        });
      }
      assert.equal(getStatus.mock.callCount(), 4);
      assert.equal(reload.mock.callCount(), 1);
      assert.equal(builds?.status?.currentBuildId, candidate.buildId);
      assert.ok(!builds?.reconnecting);
      assert.equal(client.switchBuild.mock.callCount(), 1);
    },
  );

  await t.test(
    "a fast crash rollback clears reconnecting and does not re-offer the failed build",
    async (t) => {
      t.mock.timers.enable({ apis: ["setTimeout"] });
      const { root, view, click } = mount(t);
      const reload = t.mock.fn();
      const rolledBack: BuildsStatus = {
        ...ready,
        lastOutcome: {
          attemptId: "attempt-broken",
          targetBuildId: candidate.buildId,
          previousBuildId: current.buildId,
          status: "rolled-back",
          reason: "Candidate exited with code 1 during trial",
          completedAtUtc: builtAt,
          startupLogTail: "Fatal startup error",
        },
      };
      const getStatus = t.mock.fn(async (): Promise<BuildsStatus> => rolledBack);
      getStatus.mock.mockImplementationOnce(async () => ready, 0);
      const client = {
        getStatus,
        startBuild: async () => runningJob,
        deleteBuild: async () => status,
        switchBuild: t.mock.fn(async () => switchReceipt),
        confirmTrial: async () => status,
        rollbackTrial: async () => ({
          status: "rolling-back" as const,
          targetBuildId: current.buildId,
        }),
      };
      let builds: BuildsState | undefined;
      function Probe() {
        builds = useBuilds(client, reload);
        return h(BuildBanner, { builds, onManage: () => {} });
      }
      await view(h(Probe, {}));
      await act(() => builds!.refresh());
      assert.match(root.textContent, /New build ready/);
      await click(/^switch$/i);
      assert.match(root.textContent, /waiting for Urd to reconnect/i);
      await act(async () => {
        t.mock.timers.tick(1_000);
        await Promise.resolve();
        await builds!.refresh();
      });
      assert.equal(reload.mock.callCount(), 0);
      assert.equal(builds?.reconnecting, null);
      assert.equal(builds?.status?.lastOutcome?.attemptId, "attempt-broken");
      assert.equal(root.textContent, "");
    },
  );
});

function state(status: BuildsStatus, overrides: Partial<BuildsState> = {}): BuildsState {
  const noCommand = async () => {};
  return {
    status,
    loading: false,
    error: null,
    busyAction: null,
    reconnecting: null,
    countdownSeconds: null,
    dismissedReadyBuildId: null,
    refresh: noCommand,
    startBuild: noCommand,
    deleteBuild: noCommand,
    switchBuild: noCommand,
    confirmTrial: noCommand,
    rollbackTrial: noCommand,
    dismissReadyBuild: () => {},
    ...overrides,
  };
}

function build(buildId: string, flags: Partial<BuildEntry>): BuildEntry {
  return {
    buildId,
    builtAtUtc: builtAt,
    rid: "linux-x64",
    schemaVersion: 36,
    gitCommit: "a1b2c3d",
    gitBranch: "main",
    gitDirty: false,
    isCurrent: false,
    isPrevious: false,
    isLatest: false,
    isHost: false,
    schemaCompatible: true,
    ...flags,
  };
}

const uiRoot = fileURLToPath(new URL("../../", import.meta.url));

async function loadBuildUi(t: TestContext) {
  // Use the production JSX/CSS transform without opening a socket or starting a browser.
  const vite = await createServer({
    root: uiRoot,
    configFile: false,
    appType: "custom",
    server: { middlewareMode: true, watch: null, ws: false },
  });
  t.after(() => vite.close());
  const [settings, banner, hook] = await Promise.all([
    vite.ssrLoadModule("/src/build-management/BuildsSettings.tsx") as Promise<{
      BuildsSettings: typeof import("../../src/build-management/BuildsSettings.tsx").BuildsSettings;
    }>,
    vite.ssrLoadModule("/src/build-management/BuildBanner.tsx") as Promise<{
      BuildBanner: typeof import("../../src/build-management/BuildBanner.tsx").BuildBanner;
    }>,
    vite.ssrLoadModule("/src/build-management/useBuilds.ts") as Promise<{
      useBuilds: typeof import("../../src/build-management/useBuilds.ts").useBuilds;
    }>,
  ]);
  return { ...settings, ...banner, ...hook };
}

function mount(t: TestContext) {
  const root = new TestNode("div");
  const view = (child: ComponentChild) => act(() => render(child, root as unknown as HTMLElement));
  t.after(() => view(null));
  return {
    root,
    view,
    buttons: () => root.find("button"),
    async click(name: RegExp) {
      const matches = root
        .find("button")
        .filter((button) =>
          name.test(button.attributes.get("aria-label") ?? button.textContent.trim()),
        );
      assert.equal(matches.length, 1, `expected one ${name} button in: ${root.textContent}`);
      const button = matches[0]!;
      assert.ok(
        !button.attributes.has("disabled") && button.attributes.get("aria-disabled") !== "true",
        `${name} button is disabled`,
      );
      await act(async () => {
        button.dispatchEvent(new Event("click", { cancelable: true }));
      });
    },
  };
}

// The subset of DOM mutations Preact needs for these text and button views. EventTarget
// runs the real event listeners; layout, focus and CSS are outside these unit tests.
class TestNode extends EventTarget {
  readonly childNodes: TestNode[] = [];
  readonly attributes = new Map<string, string>();
  readonly ownerDocument = testDocument;
  readonly nodeType: number;
  parentNode: TestNode | null = null;

  readonly localName: string;
  data: string;

  constructor(localName: string, data = "") {
    super();
    this.localName = localName;
    this.data = data;
    this.nodeType = localName === "#text" ? 3 : 1;
  }

  focus() {}

  get firstChild(): TestNode | null {
    return this.childNodes[0] ?? null;
  }

  get nextSibling(): TestNode | null {
    const siblings = this.parentNode?.childNodes;
    return siblings?.[siblings.indexOf(this) + 1] ?? null;
  }

  get textContent(): string {
    return this.data + this.childNodes.map((child) => child.textContent).join("");
  }

  insertBefore(node: TestNode, before: TestNode | null) {
    if (node === before) return;
    node.remove();
    const index = before ? this.childNodes.indexOf(before) : this.childNodes.length;
    assert.ok(index >= 0);
    this.childNodes.splice(index, 0, node);
    node.parentNode = this;
  }

  remove() {
    const siblings = this.parentNode?.childNodes;
    if (!siblings) return;
    siblings.splice(siblings.indexOf(this), 1);
    this.parentNode = null;
  }

  setAttribute(name: string, value: string) {
    this.attributes.set(name, String(value));
  }

  removeAttribute(name: string) {
    this.attributes.delete(name);
  }

  find(tag: string): TestNode[] {
    return this.childNodes.flatMap((child) =>
      child.localName === tag ? [child, ...child.find(tag)] : child.find(tag),
    );
  }
}

function installBrowserGlobals(t: TestContext) {
  const globals = { document: testDocument, window: new EventTarget() };
  for (const [name, value] of Object.entries(globals)) {
    const original = Object.getOwnPropertyDescriptor(globalThis, name);
    Object.defineProperty(globalThis, name, { configurable: true, value });
    t.after(() => {
      if (original) Object.defineProperty(globalThis, name, original);
      else Reflect.deleteProperty(globalThis, name);
    });
  }
}

const testDocument = Object.assign(new EventTarget(), {
  visibilityState: "visible",
  createElementNS: (_namespace: string, tag: string) => new TestNode(tag),
  createTextNode: (text: string) => new TestNode("#text", text),
});
