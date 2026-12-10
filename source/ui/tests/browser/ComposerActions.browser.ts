import assert from "node:assert/strict";
import { after, before, beforeEach, test } from "node:test";
import { chromium, type Browser, type Page } from "playwright";
import { createServer, type ViteDevServer } from "vite";
import type { ActivityNode } from "../../sessions/SessionActivity.ts";

let server: ViteDevServer;
let browser: Browser;
let page: Page;
const action = () => page.locator(".composer-action");
const input = () => page.getByRole("textbox", { name: "Message" });
const alwaysAnimate = () => page.getByRole("checkbox", { name: "Always animate" });

before(async () => {
  server = await createServer({ configFile: false, server: { port: 0 }, appType: "custom" });
  server.middlewares.use((request, response, next) => {
    if (request.url !== "/composer-actions") return next();
    response.setHeader("Content-Type", "text/html");
    response.end(
      '<!doctype html><script type="module" src="/tests/browser/ComposerActionsFixture.tsx"></script>',
    );
  });
  await server.listen();
  browser = await chromium.launch({ headless: true });
  page = await browser.newPage({ viewport: { width: 600, height: 600 } });
  page.setDefaultTimeout(5_000);
  await page.goto(`${server.resolvedUrls!.local[0]}composer-actions`);
  await page.waitForSelector(".composer-action");
});

after(async () => {
  await browser?.close();
  await server?.close();
});

beforeEach(async () => {
  await page.unrouteAll({ behavior: "wait" });
  await page.route("**/api/sessions/*/activity?*", (route) => route.fulfill({ json: null }));
  await page.emulateMedia({ reducedMotion: "no-preference" });
  await page.evaluate(() => window.composerFixture.reset());
  await page.mouse.move(0, 0);
  await input().focus();
});

void test("idle action sends a draft or continues an eligible empty conversation", async () => {
  assert.equal(await action().count(), 1);
  assert.equal(await action().getAttribute("type"), "button");
  assert.equal(await action().getAttribute("data-state"), "idle");
  assert.equal(await action().getAttribute("aria-label"), "Send");
  assert.equal(await action().isDisabled(), true);
  await input().fill("hello");
  assert.equal(await action().isEnabled(), true);
  await action().click();
  await input().fill("");
  await page.evaluate(() =>
    window.composerFixture.update({ canContinue: true, continuationAvailable: true }),
  );
  assert.equal(await action().getAttribute("aria-label"), "Continue");
  await action().click();
  assert.deepEqual(await page.evaluate(() => window.composerFixture.calls()), ["send", "continue"]);
});

void test("an acknowledged interrupt offers Resume with a draft while Enter queues it", async () => {
  await page.evaluate(() =>
    window.composerFixture.update({
      working: true,
      stopping: true,
      canContinue: true,
      continuationAvailable: true,
      queueDraft: true,
      resumeCheckpoint: true,
      interruptId: "interrupt-a",
      text: "held draft",
    }),
  );
  assert.equal(await action().getAttribute("aria-label"), "Resume");
  assert.equal(await action().isEnabled(), true);
  await action().click();
  assert.equal(await input().inputValue(), "held draft");
  await input().press("Enter");
  assert.deepEqual(await page.evaluate(() => window.composerFixture.calls()), ["continue", "send"]);
});

void test("a pending Resume offers Stop while preserving the draft", async () => {
  await page.evaluate(() =>
    window.composerFixture.update({
      working: true,
      stopping: true,
      starting: true,
      resumeCheckpoint: true,
      pendingResumeOperationId: "resume-a",
      interruptId: "interrupt-a",
      queueDraft: true,
      text: "held draft",
    }),
  );
  assert.equal(await action().getAttribute("aria-label"), "Stop");
  assert.equal(await action().isEnabled(), true);
  await action().click();
  assert.equal(await input().inputValue(), "held draft");
  await input().press("Enter");
  assert.deepEqual(await page.evaluate(() => window.composerFixture.calls()), ["stop", "send"]);
});

void test("held Resume and Stop gestures cannot target a different control token", async () => {
  await page.evaluate(() =>
    window.composerFixture.update({
      working: true,
      stopping: true,
      canContinue: true,
      resumeCheckpoint: true,
      interruptId: "interrupt-a",
      text: "draft",
    }),
  );
  const box = (await action().boundingBox())!;
  await page.mouse.move(box.x + box.width / 2, box.y + box.height / 2);
  await page.mouse.down();
  await page.evaluate(() => window.composerFixture.update({ interruptId: "interrupt-b" }));
  await page.evaluate(() => window.composerFixture.update({ interruptId: "interrupt-a" }));
  await page.mouse.up();
  assert.deepEqual(await page.evaluate(() => window.composerFixture.calls()), []);
  await page.evaluate(() =>
    window.composerFixture.update({ pendingResumeOperationId: "resume-a" }),
  );
  await action().focus();
  await page.keyboard.down("Space");
  await page.evaluate(() =>
    window.composerFixture.update({ pendingResumeOperationId: "resume-b" }),
  );
  await page.keyboard.up("Space");
  assert.deepEqual(await page.evaluate(() => window.composerFixture.calls()), []);
  await action().click();
  assert.deepEqual(await page.evaluate(() => window.composerFixture.calls()), ["stop"]);
});

void test("a held Stop cannot interrupt a newer active Resume generation", async () => {
  await page.evaluate(() =>
    window.composerFixture.update({ working: true, activeResumeOperationId: "resume-a" }),
  );
  const box = (await action().boundingBox())!;
  await page.mouse.move(box.x + box.width / 2, box.y + box.height / 2);
  await page.mouse.down();
  await page.evaluate(() => window.composerFixture.update({ activeResumeOperationId: "resume-b" }));
  await page.mouse.up();
  assert.deepEqual(await page.evaluate(() => window.composerFixture.calls()), []);
});

void test("active action stops while Enter steers, with newline and IME guards", async () => {
  await page.evaluate(() => window.composerFixture.update({ working: true, text: "steer" }));
  assert.equal(await action().getAttribute("data-state"), "working");
  assert.equal(await action().getAttribute("aria-label"), "Stop");
  await action().click();
  await input().press("Enter");
  await input().press("Shift+Enter");
  assert.match(await input().inputValue(), /\n/);
  await input().dispatchEvent("compositionstart");
  await input().press("Enter");
  await input().dispatchEvent("compositionend");
  await input().dispatchEvent("keydown", { key: "Enter", isComposing: true });
  await input().dispatchEvent("keydown", { key: "Enter", keyCode: 229 });
  assert.deepEqual(await page.evaluate(() => window.composerFixture.calls()), ["stop", "send"]);
});

void test("manual compaction allows selection and Enter queueing without replacing Stop", async () => {
  const model = page.locator(".model-picker-trigger");
  const reasoning = page.locator(".reasoning-picker-trigger");
  await page.evaluate(() =>
    window.composerFixture.update({ working: true, manualCompaction: true }),
  );
  assert.equal(await model.isEnabled(), true);
  assert.equal(await reasoning.isEnabled(), true);
  await input().fill("draft");
  assert.equal(await page.getByRole("button", { name: "Queue message", exact: true }).count(), 0);
  assert.equal(await action().getAttribute("aria-label"), "Stop");
  await page.evaluate(() => window.composerFixture.update({ selectionLocked: true }));
  assert.equal(await model.isDisabled(), true);
  assert.equal(await reasoning.isDisabled(), true);
  await input().press("Enter");
  await action().click();
  assert.deepEqual(await page.evaluate(() => window.composerFixture.calls()), ["send", "stop"]);
});

void test("activity is reachable by touch without a queue button", async () => {
  const touch = await browser.newPage({
    hasTouch: true,
    isMobile: true,
    viewport: { width: 320, height: 600 },
  });
  try {
    await touch.goto(page.url());
    await touch.evaluate(() => {
      const viewport = document.createElement("meta");
      viewport.name = "viewport";
      viewport.content = "width=device-width, initial-scale=1";
      document.head.append(viewport);
      window.composerFixture.update({ working: true, manualCompaction: true, text: "draft" });
    });
    const queue = touch.getByRole("button", { name: "Queue message" });
    const activity = touch.getByRole("button", { name: "Activity", exact: true });
    const stop = touch.locator(".composer-action");
    assert.equal(await queue.count(), 0);
    assert.ok((await stop.boundingBox())!.x + (await stop.boundingBox())!.width <= 320);
    assert.equal(await activity.isVisible(), true);
    await stop.tap();
    assert.deepEqual(await touch.evaluate(() => window.composerFixture.calls()), ["stop"]);
  } finally {
    await touch.close();
  }
});

void test("starting, stopping and unavailable stop are disabled", async () => {
  for (const [changes, state, label] of [
    [{ starting: true }, "starting", "Starting…"],
    [{ starting: false, working: true, stopping: true }, "stopping", "Stopping…"],
    [{ stopping: false, canStop: false }, "working", "Stop"],
  ] as const) {
    await page.evaluate((value) => window.composerFixture.update(value), changes);
    assert.equal(await action().getAttribute("data-state"), state);
    assert.equal(await action().getAttribute("aria-label"), label);
    assert.equal(await action().isDisabled(), true);
    await action().focus();
    await page.keyboard.press("Enter");
    await page.keyboard.press("Space");
  }
  assert.deepEqual(await page.evaluate(() => window.composerFixture.calls()), []);
});

void test("action keeps its node, focus and layout when play becomes stop", async () => {
  await input().fill("draft");
  await action().focus();
  const before = await page.evaluate(() => {
    const button = document.querySelector(".composer-action")!;
    window.composerFixture.rememberedButton = button;
    return [
      button.getBoundingClientRect().toJSON(),
      document.querySelector("textarea")!.getBoundingClientRect().toJSON(),
    ];
  });
  for (const state of [
    { starting: true },
    { starting: false, working: true },
    { stopping: true },
  ]) {
    await page.evaluate((value) => window.composerFixture.update(value), state);
    assert.equal(await action().evaluate((button) => document.activeElement === button), true);
  }
  const after = await page.evaluate(() => {
    const button = document.querySelector(".composer-action")!;
    return {
      same: button === window.composerFixture.rememberedButton,
      focused: document.activeElement === button,
      rects: [
        button.getBoundingClientRect().toJSON(),
        document.querySelector("textarea")!.getBoundingClientRect().toJSON(),
      ],
    };
  });
  assert.equal(after.same, true);
  assert.equal(after.focused, true);
  assert.deepEqual(after.rects, before);
});

void test("the action background appears on hover, not at rest or on keyboard focus", async () => {
  await input().fill("draft");
  const background = () => action().evaluate((button) => getComputedStyle(button).backgroundColor);
  const transparent = "rgba(0, 0, 0, 0)";
  for (const working of [false, true]) {
    await page.evaluate((working) => window.composerFixture.update({ working }), working);
    assert.equal(await background(), transparent);
    await action().hover();
    assert.notEqual(await background(), transparent);
    await page.mouse.move(0, 0);
  }
  await action().focus();
  assert.equal(await background(), transparent);
  assert.notEqual(
    await action().evaluate((button) => getComputedStyle(button).outlineStyle),
    "none",
  );
});

void test("button dimensions and filled versus outlined stop affordances", async () => {
  await page.emulateMedia({ reducedMotion: "reduce" });
  await input().fill("draft");
  const idle = await action().evaluate((button) => {
    const svg = button.querySelector("svg")!;
    return {
      button: button.getBoundingClientRect().toJSON(),
      svg: svg.getBoundingClientRect().toJSON(),
      composer: button.closest(".composer")!.getBoundingClientRect().toJSON(),
    };
  });
  assert.equal(idle.button.width, 32);
  assert.equal(idle.button.height, 32);
  assert.equal(idle.svg.width, 16);
  assert.equal(idle.svg.height, 16);
  assert.equal(idle.composer.right - idle.button.right, idle.composer.bottom - idle.button.bottom);
  await page.evaluate(() => window.composerFixture.update({ working: true }));
  const shapeStyle = () =>
    action()
      .locator(".composer-action-shape")
      .evaluate((shape) => {
        const style = getComputedStyle(shape);
        const box = (shape as SVGGraphicsElement).getBBox();
        return {
          fill: style.fill,
          stroke: style.stroke,
          width: (box.width * 16) / 24,
          height: (box.height * 16) / 24,
        };
      });
  const filled = await shapeStyle();
  assert.equal(filled.width, 10);
  assert.equal(filled.height, 10);
  assert.notEqual(filled.fill, "none");
  await page.evaluate(() => window.composerFixture.update({ backgroundWork: true }));
  assert.equal(await action().getAttribute("data-state"), "background");
  assert.equal(await action().getAttribute("aria-label"), "Stop");
  const outlined = await shapeStyle();
  assert.equal(outlined.fill, "rgba(0, 0, 0, 0)");
  assert.notEqual(outlined.stroke, "none");
  await action().click();
  assert.deepEqual(await page.evaluate(() => window.composerFixture.calls()), ["stop"]);
});

const activity = {
  sessionId: "session-a",
  executionId: "execution-a",
  phase: { label: "Reasoning", startedAt: "2026-12-01T00:00:00Z" },
  calls: [
    {
      requestId: "request-a",
      callId: "call-a",
      name: "bash",
      label: "build",
      startedAt: "2026-12-01T00:00:00Z",
      isBackground: false,
      stopping: false,
      agent: null,
    },
    {
      requestId: "request-b",
      callId: "call-b",
      name: "subagent",
      label: "small",
      startedAt: "2026-12-01T00:00:00Z",
      isBackground: true,
      stopping: false,
      agent: {
        sessionId: "session-child",
        executionId: "execution-child",
        title: "worker",
        phase: null,
        calls: [
          {
            requestId: "request-child",
            callId: "call-child",
            name: "bash",
            label: "server",
            startedAt: "2026-12-01T00:00:00Z",
            isBackground: true,
            stopping: false,
            agent: null,
          },
        ],
      },
    },
  ],
};

async function openActivity() {
  await page.evaluate(() => window.composerFixture.update({ working: true }));
  await input().focus();
  await page.keyboard.press("Tab");
  const dialog = page.getByRole("dialog", { name: "Activity" });
  await dialog.waitFor();
  return dialog;
}

void test("activity opens on focus and hover without stealing focus and bridges the pointer", async () => {
  await page.route("**/api/sessions/*/activity?*", (route) => route.fulfill({ json: activity }));
  const dialog = await openActivity();
  await dialog.getByRole("button", { name: "Stop build" }).waitFor();
  assert.equal(await action().evaluate((button) => document.activeElement === button), true);
  await page.keyboard.press("Escape");
  await dialog.waitFor({ state: "hidden" });
  assert.equal(await action().evaluate((button) => document.activeElement === button), true);
  await input().focus();
  await action().hover();
  await dialog.waitFor();
  assert.equal(await input().evaluate((element) => document.activeElement === element), true);
  const anchor = (await action().boundingBox())!;
  const panel = (await dialog.boundingBox())!;
  await page.mouse.move(anchor.x + anchor.width / 2, anchor.y + anchor.height / 2);
  await page.mouse.move(panel.x + panel.width / 2, panel.y + panel.height / 2, { steps: 12 });
  assert.equal(await dialog.isVisible(), true);
  await page.mouse.move(0, 0);
  await dialog.waitFor({ state: "hidden" });
  await action().click();
  assert.deepEqual(await page.evaluate(() => window.composerFixture.calls()), ["stop"]);
});

void test("touch opens Activity separately from the main Stop action", async () => {
  const touch = await browser.newPage({
    hasTouch: true,
    isMobile: true,
    viewport: { width: 320, height: 600 },
  });
  try {
    await touch.route("**/api/sessions/*/activity?*", (route) => route.fulfill({ json: activity }));
    await touch.goto(page.url());
    await touch.evaluate(() => {
      const viewport = document.createElement("meta");
      viewport.name = "viewport";
      viewport.content = "width=device-width, initial-scale=1";
      document.head.append(viewport);
      window.composerFixture.update({ working: true });
    });
    const trigger = touch.getByRole("button", { name: "Activity", exact: true });
    const stop = touch.locator(".composer-action");
    const dialog = touch.getByRole("dialog", { name: "Activity" });
    const triggerBox = (await trigger.boundingBox())!;
    const stopBox = (await stop.boundingBox())!;
    assert.ok(triggerBox.x + triggerBox.width <= stopBox.x);
    assert.ok(stopBox.x + stopBox.width <= 320);
    assert.ok(triggerBox.height >= 38);
    await trigger.tap();
    await dialog.getByRole("button", { name: "Stop build" }).waitFor();
    assert.deepEqual(await touch.evaluate(() => window.composerFixture.calls()), []);
    await trigger.tap();
    await dialog.waitFor({ state: "hidden" });
    await stop.tap();
    assert.deepEqual(await touch.evaluate(() => window.composerFixture.calls()), ["stop"]);
  } finally {
    await touch.close();
  }
});

void test("activity has nested rows, fixed slots and keyboard navigation", async () => {
  await page.route("**/api/sessions/*/activity?*", (route) => route.fulfill({ json: activity }));
  const dialog = await openActivity();
  const build = dialog.getByRole("button", { name: "Stop build" });
  const worker = dialog.getByRole("button", { name: "Stop worker" });
  const child = dialog.getByRole("button", { name: "Stop server" });
  await child.waitFor();
  assert.equal(await child.getAttribute("tabindex"), "-1");
  assert.equal(await child.locator("xpath=ancestor::li[1]/parent::ul/ancestor::li[1]").count(), 1);
  assert.equal(await dialog.locator(".activity-background").count(), 2);
  const row = build.locator("xpath=ancestor::div[contains(@class, 'activity-row')][1]");
  const positions = () =>
    row
      .locator(".activity-label, .activity-time, .activity-kind")
      .evaluateAll((elements) =>
        elements.map((element) => element.getBoundingClientRect().toJSON()),
      );
  const before = await positions();
  assert.equal(before.length, 3);
  await row.hover();
  assert.deepEqual(await positions(), before);
  await action().focus();
  await page.keyboard.press("ArrowDown");
  assert.equal(await build.evaluate((element) => element === document.activeElement), true);
  await page.keyboard.press("ArrowDown");
  assert.equal(await worker.evaluate((element) => element === document.activeElement), true);
  await page.keyboard.press("End");
  assert.equal(await child.evaluate((element) => element === document.activeElement), true);
  await page.keyboard.press("Home");
  assert.equal(await build.evaluate((element) => element === document.activeElement), true);
  await page.keyboard.press("Escape");
  await dialog.waitFor({ state: "hidden" });
  assert.equal(await action().evaluate((button) => document.activeElement === button), true);
});

void test("per-call stop targets the nested call and retains acknowledgement across polls", async () => {
  let snapshot: ActivityNode = activity;
  await page.route("**/api/sessions/*/activity?*", (route) => route.fulfill({ json: snapshot }));
  let posted: unknown;
  let url = "";
  let method = "";
  await page.route("**/api/sessions/*/activity/cancel", async (route) => {
    url = new URL(route.request().url()).pathname;
    method = route.request().method();
    posted = route.request().postDataJSON();
    await route.fulfill({ json: { requested: true } });
  });
  const dialog = await openActivity();
  const child = dialog.getByRole("button", { name: "Stop server" });
  await child.locator("xpath=ancestor::div[contains(@class, 'activity-row')][1]").hover();
  await child.click();
  assert.equal(url, "/api/sessions/session-a/activity/cancel");
  assert.equal(method, "POST");
  assert.deepEqual(posted, {
    rootExecutionId: "execution-a",
    sessionId: "session-child",
    executionId: "execution-child",
    requestId: "request-child",
    callId: "call-child",
  });
  assert.equal(await child.isDisabled(), true);
  await page.waitForResponse((response) => response.url().includes("/session-a/activity?"));
  assert.equal(await child.isDisabled(), true);
  assert.equal(await dialog.getByRole("button", { name: "Stop build" }).isEnabled(), true);
  await page.keyboard.press("Escape");
  await dialog.waitFor({ state: "hidden" });
  await page.keyboard.press("ArrowDown");
  await child.waitFor();
  assert.equal(await child.isDisabled(), true);
  await dialog.getByText("Stopping…", { exact: true }).waitFor();
  const worker = activity.calls[1]!;
  snapshot = { ...activity, calls: [activity.calls[0]!, { ...worker, agent: null }] };
  await child.waitFor({ state: "detached" });
  assert.equal(await dialog.getByText("Stopping…", { exact: true }).count(), 0);
});

void test("failed per-call stop reports an error and allows retry", async () => {
  await page.route("**/api/sessions/*/activity?*", (route) => route.fulfill({ json: activity }));
  await page.route("**/api/sessions/*/activity/cancel", (route) =>
    route.fulfill({ status: 500, json: { error: "Stop failed" } }),
  );
  const dialog = await openActivity();
  const button = dialog.getByRole("button", { name: "Stop build" });
  await button.locator("xpath=ancestor::div[contains(@class, 'activity-row')][1]").hover();
  await button.click();
  await dialog.getByText("Couldn’t confirm the stop request.").waitFor();
  assert.equal(await button.isEnabled(), true);
});

void test("activity polls only while open and switches identity", async () => {
  const requests: string[] = [];
  await page.route("**/api/sessions/*/activity?*", (route) => {
    requests.push(route.request().url());
    const url = new URL(route.request().url());
    return route.fulfill({
      json: {
        ...activity,
        sessionId: url.pathname.split("/")[3],
        executionId: url.searchParams.get("executionId"),
      },
    });
  });
  await page.evaluate(() => window.composerFixture.update({ working: true }));
  await page.waitForTimeout(1100);
  assert.equal(requests.length, 0);
  await input().focus();
  await page.keyboard.press("Tab");
  const dialog = page.getByRole("dialog", { name: "Activity" });
  await dialog.getByRole("button", { name: "Stop build" }).waitFor();
  await page.waitForTimeout(1100);
  assert.ok(requests.length >= 2);
  const next = page.waitForResponse((response) =>
    response.url().includes("/session-b/activity?executionId=execution-b"),
  );
  await page.evaluate(() =>
    window.composerFixture.update({ activitySessionId: "session-b", executionId: "execution-b" }),
  );
  await next;
  await page.keyboard.press("Escape");
  await dialog.waitFor({ state: "hidden" });
  const count = requests.length;
  await page.waitForTimeout(1200);
  assert.equal(requests.length, count);
});

void test("a late activity read cannot replace a newer execution", async () => {
  let releaseOld!: () => void;
  let oldStarted!: () => void;
  let oldFinished!: () => void;
  const oldDone = new Promise<void>((resolve) => {
    oldFinished = resolve;
  });
  const oldRequest = new Promise<void>((resolve) => {
    oldStarted = resolve;
  });
  const release = new Promise<void>((resolve) => {
    releaseOld = resolve;
  });
  await page.route("**/api/sessions/*/activity?*", async (route) => {
    const url = new URL(route.request().url());
    if (url.searchParams.get("executionId") === "execution-a") {
      oldStarted();
      await release;
      await route.fulfill({ json: activity }).catch(() => {});
      oldFinished();
      return;
    }
    await route.fulfill({
      json: {
        ...activity,
        sessionId: "session-b",
        executionId: "execution-b",
        calls: [{ ...activity.calls[0], label: "new execution" }],
      },
    });
  });
  try {
    await page.evaluate(() => window.composerFixture.update({ working: true }));
    await input().focus();
    await page.keyboard.press("Tab");
    await oldRequest;
    await page.evaluate(() =>
      window.composerFixture.update({ activitySessionId: "session-b", executionId: "execution-b" }),
    );
    const dialog = page.getByRole("dialog", { name: "Activity" });
    await dialog.getByRole("button", { name: "Stop new execution" }).waitFor();
    releaseOld();
    await oldDone;
    await page.waitForTimeout(100);
    assert.equal(await dialog.getByRole("button", { name: "Stop new execution" }).count(), 1);
    assert.equal(await dialog.getByRole("button", { name: "Stop build" }).count(), 0);
  } finally {
    releaseOld();
  }
});

void test("background activity retains the legacy names fallback when activity is unavailable", async () => {
  await page.route("**/api/sessions/*/activity?*", (route) => route.fulfill({ status: 404 }));
  await page.evaluate(() =>
    window.composerFixture.update({
      working: true,
      backgroundWork: true,
      backgroundTools: { names: ["bash", "web_read", "bash"], additionalCount: 2 },
    }),
  );
  await input().focus();
  await page.keyboard.press("Tab");
  const dialog = page.getByRole("dialog", { name: "Activity" });
  await dialog.getByText("web_read").waitFor();
  assert.equal(await dialog.getByText("bash", { exact: true }).count(), 2);
  assert.equal(await dialog.getByText("2 more").count(), 1);
});

void test("the action remains inside the composer at narrow widths", async () => {
  await page.setViewportSize({ width: 320, height: 600 });
  const bounds = await page.evaluate(() => ({
    composer: document.querySelector(".composer")!.getBoundingClientRect().toJSON(),
    action: document.querySelector(".composer-action")!.getBoundingClientRect().toJSON(),
  }));
  assert.equal(await action().count(), 1);
  assert.ok(
    bounds.action.left >= bounds.composer.left && bounds.action.right <= bounds.composer.right,
  );
  await page.setViewportSize({ width: 600, height: 600 });
});

void test("text selectors read as one phrase but keep separate menus and keyboard focus", async () => {
  const model = page.locator(".model-picker-trigger");
  const reasoning = page.locator(".reasoning-picker-trigger");
  const separator = page.locator(".composer-selection-separator");
  assert.equal(await separator.textContent(), "·");
  assert.equal(await separator.getAttribute("aria-hidden"), "true");
  const appearance = await page.locator(".composer-selections").evaluate((group) => {
    const buttons = [...group.querySelectorAll<HTMLButtonElement>(".selector")];
    const labels = buttons.map((button) => button.querySelector("span")!.getBoundingClientRect());
    const dot = group.querySelector(".composer-selection-separator")!.getBoundingClientRect();
    return {
      gaps: [dot.left - labels[0]!.right, labels[1]!.left - dot.right],
      controls: buttons.map((button) => {
        const style = getComputedStyle(button);
        return {
          size: style.fontSize,
          weight: style.fontWeight,
          color: style.color,
          height: button.getBoundingClientRect().height,
          icon: getComputedStyle(button.querySelector(".icon")!).display,
        };
      }),
      casing: getComputedStyle(buttons[1]!.querySelector("span")!).textTransform,
    };
  });
  assert.deepEqual(appearance.gaps, [4, 4]);
  assert.deepEqual(appearance.controls, [
    { size: "12px", weight: "400", color: "rgb(188, 188, 188)", height: 30, icon: "none" },
    { size: "11px", weight: "300", color: "rgb(160, 160, 160)", height: 30, icon: "none" },
  ]);
  assert.equal(appearance.casing, "lowercase");
  await page.keyboard.press("Tab");
  assert.equal(await model.evaluate((button) => document.activeElement === button), true);
  assert.equal(await model.evaluate((button) => getComputedStyle(button).outlineStyle), "solid");
  const tooltip = page.getByRole("tooltip", { name: "Fixture · gpt-6-astra" });
  await tooltip.waitFor();
  assert.equal(await model.getAttribute("aria-describedby"), await tooltip.getAttribute("id"));
  await page.keyboard.press("ArrowDown");
  const picker = page.getByRole("dialog", { name: "Choose model" });
  await picker.waitFor();
  assert.equal(
    await picker.getByRole("option", { name: /gpt-6-astra, Fixture\// }).isVisible(),
    true,
  );
  assert.equal(
    await picker.getByRole("option", { name: /gpt-6-astra, Other provider\// }).isVisible(),
    true,
  );
  assert.equal(await reasoning.getAttribute("aria-expanded"), "false");
  await page.keyboard.press("Escape");
  assert.equal(await model.evaluate((button) => button === document.activeElement), true);
  await page.keyboard.press("Tab");
  assert.equal(await reasoning.evaluate((button) => button === document.activeElement), true);
  assert.equal(
    await reasoning.evaluate((button) => getComputedStyle(button).outlineStyle),
    "solid",
  );
  await page.keyboard.press("ArrowDown");
  const menu = page.getByRole("listbox", { name: "Reasoning effort" });
  await menu.getByRole("option", { name: "Low", exact: true }).click();
  assert.equal(await reasoning.getAttribute("aria-label"), "Reasoning effort: Low");
  assert.ok((await reasoning.boundingBox())!.width >= 24, "short labels retain a usable target");
  assert.equal(await model.getAttribute("aria-label"), "Model: gpt-6-astra");
  assert.equal(await reasoning.evaluate((button) => button === document.activeElement), true);
});

void test("text selector hover brightens only the pointed label and reveals the model provider", async () => {
  const model = page.locator(".model-picker-trigger");
  const reasoning = page.locator(".reasoning-picker-trigger");
  const appearance = () =>
    page.locator(".composer-selections .selector").evaluateAll((buttons) =>
      buttons.map((button) => {
        const { color, backgroundColor } = getComputedStyle(button);
        return { color, backgroundColor, bounds: button.getBoundingClientRect().toJSON() };
      }),
    );
  assert.equal(await model.textContent(), "gpt-6-astra");
  const rest = await appearance();
  const tooltip = page.getByRole("tooltip", { name: "Fixture · gpt-6-astra" });
  for (const [index, button] of [model, reasoning].entries()) {
    await button.hover();
    assert.deepEqual(
      await appearance(),
      rest.map((style, buttonIndex) => ({
        ...style,
        color: buttonIndex === index ? "rgb(227, 227, 227)" : style.color,
      })),
    );
    if (button === model) await tooltip.waitFor();
    else await tooltip.waitFor({ state: "hidden" });
  }
});

void test("text selectors fit narrow layouts, retain touch targets and stay locked during work", async () => {
  await page.setViewportSize({ width: 320, height: 600 });
  await page.evaluate(() =>
    window.composerFixture.update({
      modelKey: "A longer model name for narrow composer layouts",
      reasoningEffort: "extraHigh",
    }),
  );
  const model = page.locator(".model-picker-trigger");
  const reasoning = page.locator(".reasoning-picker-trigger");
  const modelBox = (await model.boundingBox())!;
  const reasoningBox = (await reasoning.boundingBox())!;
  const actionBox = (await action().boundingBox())!;
  assert.ok(modelBox.x + modelBox.width <= reasoningBox.x + 0.5);
  assert.ok(reasoningBox.x + reasoningBox.width <= actionBox.x);
  assert.ok(Math.abs(modelBox.y - reasoningBox.y) < 2);
  assert.ok(actionBox.x + actionBox.width <= 320);
  await model.hover();
  await page
    .getByRole("tooltip", { name: "Fixture · A longer model name for narrow composer layouts" })
    .waitFor();
  await page.mouse.move(0, 0);
  await page.evaluate(() => window.composerFixture.update({ working: true }));
  assert.equal(await model.isDisabled(), true);
  assert.equal(await reasoning.isDisabled(), true);
  await page.setViewportSize({ width: 600, height: 600 });
  const touch = await browser.newPage({ hasTouch: true, viewport: { width: 320, height: 600 } });
  try {
    await touch.goto(page.url());
    await touch.locator(".reasoning-picker-trigger").waitFor();
    const heights = await touch
      .locator(".composer-selections .selector")
      .evaluateAll((buttons) => buttons.map((button) => button.getBoundingClientRect().height));
    assert.deepEqual(heights, [38, 38]);
  } finally {
    await touch.close();
  }
});

void test("always animate restores composer transitions under reduced motion", async () => {
  await page.emulateMedia({ reducedMotion: "reduce" });
  await page.waitForFunction(() => document.documentElement.hasAttribute("data-reduced-motion"));
  assert.equal(await alwaysAnimate().isChecked(), false);
  const transitionDuration = () =>
    page
      .locator(".composer-action-shape")
      .evaluate((shape) => getComputedStyle(shape).transitionDuration);
  assert.equal(await transitionDuration(), "0s");

  await alwaysAnimate().check();
  await page.waitForFunction(() =>
    getComputedStyle(document.querySelector(".composer-action-shape")!)
      .transitionDuration.split(",")
      .some((duration) => parseFloat(duration) > 0),
  );

  await alwaysAnimate().uncheck();
  await page.waitForFunction(
    () =>
      getComputedStyle(document.querySelector(".composer-action-shape")!).transitionDuration ===
      "0s",
  );
  assert.equal(await alwaysAnimate().isChecked(), false);
});

void test("reduced motion removes action transitions", async () => {
  await page.emulateMedia({ reducedMotion: "reduce" });
  await page.waitForFunction(() => document.documentElement.hasAttribute("data-reduced-motion"));
  await page.evaluate(() => window.composerFixture.update({ text: "draft", working: true }));
  const durations = await action().evaluate((button) =>
    [button, ...button.querySelectorAll("*")].map(
      (element) => getComputedStyle(element).transitionDuration,
    ),
  );
  for (const duration of durations)
    assert.ok(
      duration.split(",").every((value) => parseFloat(value) === 0),
      duration,
    );
});

void test("a held stop cannot target a different execution", async () => {
  await page.evaluate(() => window.composerFixture.update({ working: true }));
  const box = (await action().boundingBox())!;
  await page.mouse.move(box.x + box.width / 2, box.y + box.height / 2);
  await page.mouse.down();
  await page.evaluate(() => window.composerFixture.update({ executionId: "execution-b" }));
  await page.mouse.up();
  assert.deepEqual(await page.evaluate(() => window.composerFixture.calls()), []);
  await action().click();
  assert.deepEqual(await page.evaluate(() => window.composerFixture.calls()), ["stop"]);
});

void test("a play press cannot become stop before pointer or keyboard release", async () => {
  await input().fill("draft");
  const box = (await action().boundingBox())!;
  await page.mouse.move(box.x + box.width / 2, box.y + box.height / 2);
  await page.mouse.down();
  await page.evaluate(() => window.composerFixture.update({ working: true }));
  await page.mouse.up();
  assert.deepEqual(await page.evaluate(() => window.composerFixture.calls()), []);
  await page.evaluate(() => window.composerFixture.update({ working: false }));
  await action().focus();
  await page.keyboard.down("Space");
  await page.evaluate(() => window.composerFixture.update({ working: true }));
  await page.keyboard.up("Space");
  assert.deepEqual(await page.evaluate(() => window.composerFixture.calls()), []);
  await page.evaluate(() => window.composerFixture.update({ working: false }));
  await page.mouse.down();
  await page.evaluate(() => window.composerFixture.update({ starting: true }));
  await page.evaluate(() => window.composerFixture.update({ starting: false, working: true }));
  await page.mouse.up();
  assert.deepEqual(await page.evaluate(() => window.composerFixture.calls()), []);
  await page.evaluate(() => window.composerFixture.update({ working: false }));
  await action().focus();
  await page.keyboard.down("Space");
  await page.evaluate(() => window.composerFixture.update({ starting: true }));
  await page.evaluate(() => window.composerFixture.update({ starting: false, working: true }));
  await page.keyboard.up("Space");
  assert.deepEqual(await page.evaluate(() => window.composerFixture.calls()), []);
  await action().click();
  assert.deepEqual(await page.evaluate(() => window.composerFixture.calls()), ["stop"]);
});
