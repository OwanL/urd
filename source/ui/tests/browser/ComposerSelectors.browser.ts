import assert from "node:assert/strict";
import { test } from "node:test";
import { chromium, type Browser, type Route } from "playwright";
import { createServer } from "vite";
import { newChat } from "../../chat/ChatState.ts";
import type { ProviderModelCatalog } from "../../providers/ProviderModels.ts";
import { emptyWorkspace, encodeWorkspace } from "../../workspace/WorkspaceState.ts";
import { selection, sessionId } from "../workspace/WorkspaceCommandsFixture.ts";

void test("composer model and reasoning selectors retain usable styling and hit targets", async (t) => {
  const server = await createServer({ server: { port: 0 }, appType: "custom" });
  let browser: Browser | undefined;
  t.after(async () => {
    try {
      await browser?.close();
    } finally {
      await server.close();
    }
  });
  server.middlewares.use((request, response, next) => {
    if (request.url !== "/composer-selectors-test") return next();
    response.setHeader("Content-Type", "text/html");
    response.end(
      '<!doctype html><script type="module" src="/tests/browser/CopilotReasoningFixture.tsx"></script>',
    );
  });
  await server.listen();
  browser = await chromium.launch();

  const connection = {
    ...selection.connection,
    route: "gitHubCopilot",
    endpoint: "https://api.individual.githubcopilot.com/",
    authentication: "oAuth",
  } as const;
  const modelCatalog = {
    connectionId: connection.id,
    refreshedAt: "2026-11-01T00:00:00Z",
    models: [
      {
        id: "responses",
        name: "Responses Model",
        api: "openAIResponses",
        reasoningEfforts: ["medium", "high"],
      },
    ],
  } satisfies ProviderModelCatalog;
  const chosen = {
    ...selection,
    connection,
    modelId: "responses",
    modelApi: "openAIResponses",
    reasoningEffort: "medium",
  } as const;
  const workspace = emptyWorkspace();
  workspace.tabs = [sessionId];
  workspace.activeId = sessionId;
  workspace.lastSelection = chosen;
  workspace.chats[sessionId] = newChat(chosen);

  const context = await browser.newContext({
    viewport: { width: 600, height: 600 },
    reducedMotion: "reduce",
  });
  const page = await context.newPage();
  page.setDefaultTimeout(5_000);
  await page.addInitScript(
    ([key, json]) => sessionStorage.setItem(key!, json!),
    ["urd.workspace.v1", encodeWorkspace(workspace)],
  );
  const mockApi = async (route: Route) => {
    switch (new URL(route.request().url()).pathname) {
      case "/api/workspace/tabs":
        return route.fulfill({ json: { revision: 0, tabs: workspace.tabs, pinnedCount: 0 } });
      case "/api/sessions":
        return route.fulfill({ json: { sessionIds: workspace.tabs, nextCursor: null } });
      case "/api/sessions/snoozed":
        return route.fulfill({ json: { now: modelCatalog.refreshedAt, sessions: [] } });
      case "/api/providers":
      case "/api/providers/available":
        return route.fulfill({ json: [connection] });
      case `/api/providers/${connection.id}/models`:
      case `/api/providers/${connection.id}/models/refresh`:
        return route.fulfill({ json: modelCatalog });
      case `/api/providers/${connection.id}/model-settings`:
        return route.fulfill({ json: [] });
      case "/api/preferences":
        return route.fulfill({
          json: { modelChoices: { small: [], medium: [], large: [] }, modelFavorites: [] },
        });
      default:
        return route.fulfill({ status: 404 });
    }
  };
  await page.route("**/api/**", mockApi);
  await page.goto(`${server.resolvedUrls!.local[0]}composer-selectors-test`);
  const composer = page.getByRole("form", { name: "Message composer" });
  const model = composer.getByRole("button", { name: /^Model:/ });
  const reasoning = composer.getByRole("button", { name: /^Reasoning effort:/ });
  await model.waitFor();
  await reasoning.waitFor();

  const selectorMetrics = (button: typeof model) =>
    button.evaluate((element) => {
      const style = getComputedStyle(element);
      const icon = element.querySelector(".icon")!;
      return {
        width: element.getBoundingClientRect().width,
        height: element.getBoundingClientRect().height,
        fontSize: style.fontSize,
        gap: style.gap,
        chevronWidth: icon.getBoundingClientRect().width,
        chevronHeight: icon.getBoundingClientRect().height,
      };
    });
  for (const trigger of [model, reasoning]) {
    const metrics = await selectorMetrics(trigger);
    assert.equal(metrics.height, 32);
    assert.equal(metrics.fontSize, "13px");
    assert.equal(metrics.gap, "8px");
    assert.equal(metrics.chevronWidth, 10);
    assert.equal(metrics.chevronHeight, 10);
  }
  assert.ok((await selectorMetrics(model)).width > 0);
  assert.ok((await selectorMetrics(reasoning)).width > 0);
  assert.equal(
    await page.locator(".composer-selections").evaluate((element) => getComputedStyle(element).gap),
    "8px",
  );
  for (const trigger of [model, reasoning]) {
    await trigger.hover();
    assert.notEqual(
      await trigger.evaluate((element) => getComputedStyle(element).backgroundColor),
      "rgba(0, 0, 0, 0)",
      "hover highlights the selector without waiting for an animation",
    );
  }

  await model.click();
  assert.equal(await model.getAttribute("aria-expanded"), "true");
  assert.equal(await reasoning.getAttribute("aria-expanded"), "false");
  await page.keyboard.press("Escape");
  assert.equal(await model.getAttribute("aria-expanded"), "false");
  assert.equal(await model.evaluate((element) => document.activeElement === element), true);
  await reasoning.click();
  assert.equal(await reasoning.getAttribute("aria-expanded"), "true");
  assert.equal(await model.getAttribute("aria-expanded"), "false");
  await page.keyboard.press("Escape");
  assert.equal(await reasoning.getAttribute("aria-expanded"), "false");
  assert.equal(await reasoning.evaluate((element) => document.activeElement === element), true);

  await model.focus();
  await page.keyboard.press("Tab");
  const focused = await page.evaluate(() => {
    const element = document.activeElement as HTMLElement;
    return {
      className: element.className,
      outlineStyle: getComputedStyle(element).outlineStyle,
      focusVisible: element.matches(":focus-visible"),
      background: getComputedStyle(element).backgroundColor,
    };
  });
  assert.match(String(focused.className), /reasoning-picker-trigger/);
  assert.equal(focused.focusVisible, true, "keyboard navigation must expose visible focus");
  assert.notEqual(focused.outlineStyle, "none", "keyboard focus outline is not visible");
  assert.notEqual(focused.background, "rgba(0, 0, 0, 0)", "keyboard focus highlights the selector");
  await page.emulateMedia({ reducedMotion: "no-preference" });
  assert.ok(
    await model.evaluate((element) =>
      getComputedStyle(element)
        .transitionDuration.split(",")
        .some((duration) => parseFloat(duration) > 0),
    ),
    "normal motion uses a brief colour transition",
  );
  await page.emulateMedia({ reducedMotion: "reduce" });
  const reducedMotionDurations = await model.evaluate(
    (element) => getComputedStyle(element).transitionDuration,
  );
  assert.ok(
    reducedMotionDurations.split(",").every((duration) => parseFloat(duration) === 0),
    `reduced motion transition duration is ${reducedMotionDurations}`,
  );

  await page.setViewportSize({ width: 320, height: 600 });
  const narrowBounds = await page.evaluate(() => {
    const composerBox = document.querySelector(".composer")!.getBoundingClientRect();
    return [".model-picker-trigger", ".reasoning-picker-trigger", ".composer-action"].map(
      (selector) => {
        const box = document.querySelector(selector)!.getBoundingClientRect();
        return box.left >= composerBox.left && box.right <= composerBox.right;
      },
    );
  });
  assert.deepEqual(
    narrowBounds,
    [true, true, true],
    "selectors and send button stay within the composer at 320px",
  );
  await context.close();

  const touchContext = await browser.newContext({
    viewport: { width: 600, height: 600 },
    isMobile: true,
    hasTouch: true,
  });
  const touchPage = await touchContext.newPage();
  await touchPage.addInitScript(
    ([key, json]) => sessionStorage.setItem(key!, json!),
    ["urd.workspace.v1", encodeWorkspace(workspace)],
  );
  await touchPage.route("**/api/**", mockApi);
  await touchPage.goto(`${server.resolvedUrls!.local[0]}composer-selectors-test`);
  const touchComposer = touchPage.getByRole("form", { name: "Message composer" });
  for (const button of [
    touchComposer.getByRole("button", { name: /^Model:/ }),
    touchComposer.getByRole("button", { name: /^Reasoning effort:/ }),
  ]) {
    await button.waitFor();
    assert.equal(await button.evaluate((element) => getComputedStyle(element).minHeight), "38px");
    assert.equal(await button.evaluate((element) => element.getBoundingClientRect().height), 38);
  }
  await touchContext.close();
});
