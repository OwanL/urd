import assert from "node:assert/strict";
import { describe, test, type TestContext } from "node:test";
import type { BrowserContext, Locator, Page } from "playwright";
import { afterPaint } from "../../support/AfterPaint.ts";
import { viteBrowserFixture } from "../../support/ViteBrowserFixture.ts";

const fixture = viteBrowserFixture("ModelPickerFixture");
let context: BrowserContext;
let page: Page;
type ModelId = { connectionId: string; modelId: string };
let hiddenModels: ModelId[] = [];
let failSave = false;
let saves: { models: ModelId[]; hidden: boolean }[] = [];
const sameModel = (a: ModelId, b: ModelId) =>
  a.connectionId === b.connectionId && a.modelId === b.modelId;
const snapshot = () => ({
  workingDirectory: null,
  compactionTriggerTokenCount: null,
  modelChoices: {
    tools: { bucket: null, connectionId: null, modelId: null },
    skills: { bucket: null, connectionId: null, modelId: null },
    instructions: { bucket: null, connectionId: null, modelId: null },
    title: { bucket: null, connectionId: null, modelId: null },
    small: [],
    medium: [],
    large: [],
  },
  protectedResources: { tools: [], skills: [], instructions: [] },
  subagentProviderConnectionIds: null,
  modelFavorites: [],
  maxSubagentDepth: 4,
  hiddenModels,
});
async function setup(t: TestContext, mobile = false) {
  hiddenModels = [];
  saves = [];
  failSave = false;
  context = await fixture.newContext(
    t,
    mobile
      ? { viewport: { width: 390, height: 640 }, isMobile: true, hasTouch: true }
      : { viewport: { width: 900, height: 600 } },
  );
  context.setDefaultTimeout(10_000);
  await context.route("**/api/preferences**", async (route) => {
    if (route.request().method() === "GET") return route.fulfill({ json: snapshot() });
    const change = route.request().postDataJSON() as { models: ModelId[]; hidden: boolean };
    saves.push(change);
    if (failSave) return route.fulfill({ status: 500, json: { error: "save failed" } });
    for (const item of change.models) {
      hiddenModels = hiddenModels.filter((existing) => !sameModel(existing, item));
      if (change.hidden) hiddenModels.push(item);
    }
    return route.fulfill({ json: snapshot() });
  });
  page = await context.newPage();
}
const saveHidden = async (action: () => Promise<unknown>) => {
  const response = page.waitForResponse(
    (r) => r.url().endsWith("/api/preferences/hidden-models") && r.request().method() === "POST",
  );
  await action();
  await response;
};

const url = (query = "") => fixture.url(query);
const trigger = () => page.getByRole("button", { name: "Model: Choose model" });
const search = () => page.getByRole("combobox", { name: "Search models" });
const selection = () => page.getByRole("status", { name: "Selected model" });
const model = (name: RegExp, target = page) => target.getByRole("option", { name });
const hide = () => page.getByRole("menuitem", { name: "Hide model" });
const hidden = () => page.getByRole("button", { name: /^Hidden models/ });
const focused = (locator: Locator) =>
  locator.evaluate((element) => element === document.activeElement);
async function assertDetailsBeside(row: Locator) {
  // ResizeObserver schedules placement for the next frame after resizing or changing rows.
  await afterPaint(page);
  const { picker, anchor, details, fits } = await row.evaluate((option) => {
    const card = document.querySelector(".model-picker-details")!;
    const content = card.querySelector(".model-picker-details-content")!;
    return {
      picker: option.closest(".model-picker-popover")!.getBoundingClientRect().toJSON() as DOMRect,
      anchor: option.getBoundingClientRect().toJSON() as DOMRect,
      details: card.getBoundingClientRect().toJSON() as DOMRect,
      fits:
        content.scrollHeight <= content.clientHeight && content.scrollWidth <= content.clientWidth,
    };
  });
  const viewport = page.viewportSize()!;
  assert.ok(details.x >= picker.x + picker.width, "details must stay to the right of the list");
  assert.ok(details.x + details.width <= viewport.width, "details run off the right edge");
  assert.ok(details.y >= 0 && details.y + details.height <= viewport.height);
  assert.ok(
    Math.abs(details.y - Math.max(8, anchor.y - details.height)) < 1,
    `card follows the row: ${JSON.stringify({ anchor, details, viewport })}`,
  );
  assert.ok(fits, "details are cut off");
}

void describe("model picker", { concurrency: false }, () => {
  void test("touch opens for browsing, mouse and keyboard open for search", async (t) => {
    await setup(t, true);
    await page.goto(await url());
    await trigger().tap();
    assert.ok(await focused(page.locator(".model-picker-popover")));
    assert.equal(await search().evaluate((input) => getComputedStyle(input).fontSize), "16px");
    await search().tap();
    await page.keyboard.insertText("Model");
    assert.equal(await search().inputValue(), "Model");

    await page.keyboard.press("Escape");
    await trigger().tap();
    await page.keyboard.press("Tab");
    assert.ok(await focused(search()));
    await page.keyboard.press("Escape");
    await trigger().click();
    assert.ok(await focused(search()));
    await page.keyboard.press("Escape");
    await trigger().press("Enter");
    assert.ok(await focused(search()));
  });
  void test("details stay reachable when resizing from desktop to narrow while hovering", async (t) => {
    await setup(t);
    await page.clock.install();
    await page.goto(await url("?many-models"));
    await trigger().click();
    // The third row moves out from under a stationary pointer when the labels wrap.
    const row = page.locator(".model-picker-option").nth(1);
    await row.hover();
    await page.clock.fastForward(500);
    const details = page.locator(".model-picker-details");
    await details.waitFor();
    await assertDetailsBeside(row);
    await page.setViewportSize({ width: 390, height: 667 });
    await assertDetailsBeside(row);
    await details.hover();
    await page.clock.fastForward(1_000);
    assert.ok(await details.isVisible(), "entering the card must cancel hover dismissal");
  });
  void test("hides one connection's model, synchronizes tabs and restores after reload", async (t) => {
    await setup(t);
    await page.goto(await url("?second-picker"));
    await trigger().click();
    await model(/Model A, Provider Two/).click();
    const chosen = page.getByRole("button", { name: "Model: Model A · Provider Two" });
    await chosen.click();
    const otherTab = await context.newPage();
    await otherTab.goto(await url());
    await otherTab.getByRole("button", { name: "Model: Choose model" }).click();

    await model(/Model A, Provider One/).click({ button: "right" });
    assert.equal(await focused(hide()), true);
    await page.keyboard.press("Escape");
    assert.equal(await focused(search()), true);
    assert.equal(await hide().count(), 0);
    await search().press("ContextMenu");
    await saveHidden(() => hide().press("Enter"));
    await model(/Model A, Provider One/, otherTab).waitFor({ state: "detached" });
    assert.equal(await selection().textContent(), "two/model-a");
    assert.equal(await model(/Model A, Provider Two/).getAttribute("aria-selected"), "true");
    await search().fill("model-a");
    assert.equal(await page.getByRole("option").count(), 1);
    assert.equal(
      await model(/Model A, Provider Two/)
        .locator(".model-picker-model-id")
        .textContent(),
      "model-a",
    );
    assert.equal(
      await page.locator(".model-picker-hidden-row .model-picker-model-id").textContent(),
      "model-a",
    );
    assert.equal(await hidden().count(), 0);
    assert.equal(
      await page.getByRole("list", { name: "Hidden models" }).getByRole("listitem").count(),
      1,
    );
    await search().fill("Model A");
    assert.equal(
      await model(/Model A, Provider Two/)
        .locator(".model-picker-model-id")
        .count(),
      0,
    );
    assert.equal(await page.locator(".model-picker-hidden-row .model-picker-model-id").count(), 0);
    assert.equal(await page.getByRole("option", { name: /Model A, Provider Two/ }).count(), 1);
    assert.equal(await page.getByRole("button", { name: /Model A, Provider One/ }).count(), 1);
    await search().fill("model-a");

    await page.keyboard.press("Escape");
    await page.getByRole("button", { name: "Model: Another model" }).click();
    assert.equal(await model(/Model A, Provider One/).count(), 0);
    await page.reload();
    await page.getByRole("button", { name: "Toggle Provider One" }).click();
    await trigger().click();
    assert.equal(await hidden().count(), 0);
    await page.keyboard.press("Escape");
    await page.getByRole("button", { name: "Toggle Provider One" }).click();
    await trigger().click();
    assert.equal(await hidden().textContent(), "Hidden models (1)");
    await hidden().click();
    const hiddenRow = page.locator(".model-picker-hidden-row");
    await hiddenRow.click();
    assert.equal(await selection().textContent(), "one/model-a");
    await page.getByRole("button", { name: "Model: Model A · Provider One" }).click();
    await hidden().click();
    const selectedHiddenRow = page.locator(".model-picker-hidden-row");
    assert.equal(await selectedHiddenRow.getAttribute("aria-pressed"), "true");
    await selectedHiddenRow.focus();
    assert.equal(await focused(selectedHiddenRow), true);
    await selectedHiddenRow.press("ContextMenu");
    await saveHidden(() =>
      page.getByRole("menuitem", { name: "Unhide", exact: true }).press("Enter"),
    );
    await model(/Model A, Provider One/).waitFor();
    assert.equal(await focused(search()), true);
    assert.equal(await selection().textContent(), "one/model-a");
    await model(/Model A, Provider One/, otherTab).waitFor();
  });

  void test("failed saves do not change hidden membership", async (t) => {
    await setup(t);
    failSave = true;
    await page.goto(await url());
    await trigger().click();
    await model(/Model C/).click({ button: "right" });
    await saveHidden(() => hide().click());
    await page.getByText("Could not save hidden models.").waitFor();
    assert.equal(await model(/Model C/).isVisible(), true);
    assert.equal(await hidden().count(), 0);
    assert.deepEqual(hiddenModels, []);
  });
});
