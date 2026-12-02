import assert from "node:assert/strict";
import { after, before, beforeEach, test } from "node:test";
import { chromium, type Browser, type Page } from "playwright";
import { createServer, type ViteDevServer } from "vite";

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
  await page.goto(`${server.resolvedUrls!.local[0]}composer-actions`);
  await page.waitForSelector(".composer-action");
});

after(async () => {
  await browser?.close();
  await server?.close();
});

beforeEach(async () => {
  await page.emulateMedia({ reducedMotion: "no-preference" });
  await page.evaluate(() => window.composerFixture.reset());
  await page.mouse.move(0, 0);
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
  assert.equal(await action().getAttribute("aria-label"), "Stop background tools");
  const outlined = await shapeStyle();
  assert.equal(outlined.fill, "rgba(0, 0, 0, 0)");
  assert.notEqual(outlined.stroke, "none");
  await action().click();
  assert.deepEqual(await page.evaluate(() => window.composerFixture.calls()), ["stop"]);
});

void test("background Stop lists running calls on focus and hover without changing activation", async () => {
  await page.evaluate(() =>
    window.composerFixture.update({
      working: true,
      backgroundWork: true,
      backgroundTools: { names: ["bash", "web_read", "bash"], additionalCount: 2 },
    }),
  );
  const tooltip = page.getByRole("tooltip");
  const names = tooltip.getByRole("listitem");
  await input().focus();
  await page.keyboard.press("Tab");
  await names.first().waitFor({ timeout: 3_000 });
  assert.deepEqual(await names.allTextContents(), ["bash", "web_read", "bash", "2 more"]);
  await page.keyboard.press("Escape");
  await tooltip.waitFor({ state: "hidden" });
  await input().focus();
  await action().hover();
  await names.first().waitFor({ timeout: 3_000 });
  await tooltip.hover();
  await page.evaluate(() =>
    window.composerFixture.update({ backgroundTools: { names: ["web_read"], additionalCount: 0 } }),
  );
  assert.deepEqual(await names.allTextContents(), ["web_read"]);
  await page.evaluate(() => window.composerFixture.update({ backgroundWork: false }));
  assert.equal(await names.count(), 0);
  await page.evaluate(() => window.composerFixture.update({ backgroundWork: true }));
  await action().click();
  assert.deepEqual(await page.evaluate(() => window.composerFixture.calls()), ["stop"]);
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
  await page.keyboard.press("ArrowDown");
  await page.getByRole("dialog", { name: "Choose model" }).waitFor();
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

void test("text selector hover brightens only the pointed label without a box or tooltip", async () => {
  const model = page.locator(".model-picker-trigger");
  const reasoning = page.locator(".reasoning-picker-trigger");
  const appearance = () =>
    page.locator(".composer-selections .selector").evaluateAll((buttons) =>
      buttons.map((button) => {
        const { color, backgroundColor } = getComputedStyle(button);
        return { color, backgroundColor, bounds: button.getBoundingClientRect().toJSON() };
      }),
    );
  const rest = await appearance();
  for (const [index, button] of [model, reasoning].entries()) {
    await button.hover();
    assert.deepEqual(
      await appearance(),
      rest.map((style, buttonIndex) => ({
        ...style,
        color: buttonIndex === index ? "rgb(227, 227, 227)" : style.color,
      })),
    );
    await page.waitForTimeout(450);
    assert.equal(await page.getByRole("tooltip").count(), 0);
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
    .getByRole("tooltip", { name: "A longer model name for narrow composer layouts" })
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
