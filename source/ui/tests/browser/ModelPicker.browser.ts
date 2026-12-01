import assert from "node:assert/strict";
import { after, afterEach, before, beforeEach, test } from "node:test";
import { chromium, type Browser, type BrowserContext, type Locator, type Page } from "playwright";
import { createServer, type ViteDevServer } from "vite";

let server: ViteDevServer;
let browser: Browser;
let context: BrowserContext;
let page: Page;

const url = (query = "") => `${server.resolvedUrls!.local[0]}model-picker-test${query}`;
const trigger = () => page.getByRole("button", { name: "Model: Choose model" });
const search = () => page.getByRole("combobox", { name: "Search models" });
const selection = () => page.getByRole("status", { name: "Selected model" });
const model = (name: RegExp, target = page) => target.getByRole("option", { name });
const hide = () => page.getByRole("menuitem", { name: "Hide model" });
const hidden = () => page.getByRole("button", { name: /^Hidden models/ });
const focused = (locator: Locator) =>
  locator.evaluate((element) => element === document.activeElement);

before(async () => {
  server = await createServer({ configFile: false, server: { port: 0 }, appType: "custom" });
  server.middlewares.use((request, response, next) => {
    const path = new URL(request.url ?? "/", "http://localhost").pathname;
    if (path !== "/model-picker-test") return next();
    response.setHeader("Content-Type", "text/html");
    response.end(
      '<!doctype html><script type="module" src="/tests/browser/ModelPickerFixture.tsx"></script>',
    );
  });
  await server.listen();
  browser = await chromium.launch({ headless: true });
});

beforeEach(async () => {
  context = await browser.newContext({ viewport: { width: 900, height: 600 } });
  context.setDefaultTimeout(4000);
  page = await context.newPage();
});

afterEach(async () => context?.close());
after(async () => {
  await browser?.close();
  await server?.close();
});

void test("keeps providers in compact, bounded rows on a narrow screen", async () => {
  await context.close();
  context = await browser.newContext({ viewport: { width: 320, height: 450 }, hasTouch: true });
  context.setDefaultTimeout(4000);
  page = await context.newPage();
  await page.goto(url("?many-models"));
  await trigger().tap();
  const options = page.getByRole("option");
  assert.equal(await options.count(), 20);
  assert.match((await options.first().textContent()) ?? "", /Model C.*Provider Two/);
  const provider = model(/Model A, Provider One/).getByText("Provider One");
  assert.equal(await provider.isVisible(), true);
  assert.equal(await page.getByRole("button", { name: /^Sort by/ }).count(), 0);
  const bounds = await page.getByRole("dialog", { name: "Choose model" }).boundingBox();
  assert.ok(bounds && bounds.width <= 340 && bounds.height <= 400);
  assert.ok(bounds.x >= 8 && bounds.y >= 8);
  assert.ok(bounds.x + bounds.width <= 312 && bounds.y + bounds.height <= 442);
  assert.equal(
    await page
      .getByRole("listbox", { name: "Models" })
      .evaluate((element) => element.scrollHeight > element.clientHeight),
    true,
  );
  assert.equal(await page.getByRole("button", { name: /^Details for / }).count(), 0);
  await model(/Model C/).tap();
  assert.equal(await selection().textContent(), "two/model-c");
});

void test("searches model label, raw ID and provider without unintended selection", async () => {
  await page.goto(url());
  await trigger().click();
  await search().press("Enter");
  assert.equal(await selection().textContent(), "");
  await search().fill("20261128");
  assert.match((await model(/Claude Haiku/).textContent()) ?? "", /claude-haiku-4\.5-20261128/);
  await search().fill("Provider One");
  assert.equal(await page.getByRole("option").count(), 2);
  await search().fill("Model A");
  await search().press("End");
  await search().press("Enter");
  assert.equal(await selection().textContent(), "two/model-a");
  const chosen = page.getByRole("button", { name: "Model: Model A · Provider Two" });
  assert.equal(await focused(chosen), true);
  await chosen.click();
  assert.equal(await page.getByRole("option", { selected: true }).count(), 1);
});

void test("reveals row details on hover and keyboard without inline controls", async () => {
  await page.goto(url());
  await trigger().click();
  await search().fill("Provider One");
  const row = model(/Model A, Provider One/);
  const details = page.getByRole("dialog", { name: "Model A details" });
  assert.equal(await page.getByRole("button", { name: /^Details for / }).count(), 0);
  await row.hover();
  await details.waitFor();
  await details.hover();
  assert.equal(await details.textContent(), "Input$1/MOutput$5/MCache$0.1/MImagesYes");
  assert.equal(await selection().textContent(), "");

  // Briefly enter a neighbor, then return to the current details before its 300ms reveal.
  const neighbor = model(/Claude Haiku 4\.5, Provider One/);
  await neighbor.hover();
  await details.hover();
  await page.waitForTimeout(350);
  assert.equal(await details.getAttribute("aria-label"), "Model A details");
  assert.equal(await details.textContent(), "Input$1/MOutput$5/MCache$0.1/MImagesYes");

  await page.keyboard.press("Escape");
  await details.waitFor({ state: "hidden" });
  assert.equal(await search().isVisible(), true);

  await search().fill("Provider Two");
  await search().press("End");
  await details.waitFor();
  assert.match((await details.textContent()) ?? "", /Input—Output—Cache—ImagesNo/);
  await page.keyboard.press("Escape");
  await details.waitFor({ state: "hidden" });
  assert.equal(await search().isVisible(), true);
  await page.keyboard.press("Escape");
  assert.equal(await search().count(), 0);
});

void test("positions details diagonally with a connected pointer on either side", async () => {
  await page.setViewportSize({ width: 1000, height: 600 });
  for (const side of ["right", "left"] as const) {
    await page.goto(url());
    await page
      .locator(".model-picker")
      .first()
      .evaluate((element, side) => {
        Object.assign((element as HTMLElement).style, {
          position: "fixed",
          top: "350px",
          left: side === "right" ? "40px" : "620px",
        });
      }, side);
    await trigger().click();
    const row = model(/Model A, Provider One/);
    await row.hover();
    const details = page.getByRole("dialog", { name: "Model A details" });
    await details.waitFor();
    const rowBounds = await row.boundingBox();
    const panel = await details.boundingBox();
    assert.ok(rowBounds && panel);
    assert.ok(Math.abs(rowBounds.y - (panel.y + panel.height) - 18) < 1);
    const panelEdge = side === "right" ? panel.x : panel.x + panel.width;
    const rowEdge = side === "right" ? rowBounds.x + rowBounds.width : rowBounds.x;
    assert.ok(Math.abs(panelEdge - rowEdge) < 1, `${side} edges align`);
    assert.equal(await details.getAttribute("data-diagonal-side"), side);
    const tail = details.locator(".model-picker-details-tail");
    const tailBounds = await tail.boundingBox();
    assert.ok(tailBounds);
    assert.equal(tailBounds.width, 32);
    assert.equal(tailBounds.height, 19);
    assert.ok(Math.abs(tailBounds.y + tailBounds.height - rowBounds.y) < 1);
    const direction = side === "right" ? 1 : -1;
    const tip = side === "right" ? tailBounds.x : tailBounds.x + tailBounds.width;
    assert.ok(Math.abs(tip - (rowEdge - direction * 8)) < 1);
    assert.notEqual(await tail.evaluate((element) => getComputedStyle(element).clipPath), "none");
    assert.ok(panel.x >= 8 && panel.x + panel.width <= 992);

    // Move slowly through the connector, longer than the normal close grace.
    await page.mouse.move(rowEdge - direction * 8, rowBounds.y + 2);
    for (let step = 0; step <= 12; step++) {
      await page.mouse.move(
        rowEdge - direction * 8 + direction * step * 2,
        rowBounds.y - step * 1.5,
      );
      await page.waitForTimeout(30);
    }
    await page.mouse.move(rowEdge + direction * 16, panel.y + panel.height - 2);
    await page.waitForTimeout(300);
    assert.equal(await details.isVisible(), true);
    assert.equal(await selection().textContent(), "");
  }
});

void test("keeps compact details connected to the row within narrow viewports", async () => {
  await page.setViewportSize({ width: 320, height: 300 });
  await page.goto(url());
  await trigger().click();
  const row = model(/Model A, Provider One/);
  await row.hover();
  const details = page.getByRole("dialog", { name: "Model A details" });
  await details.waitFor();
  await page.waitForTimeout(150);

  const assertConnectedAndVisible = async () => {
    const rowBounds = await row.boundingBox();
    const detailsBounds = await details.boundingBox();
    assert.ok(rowBounds && detailsBounds);
    const viewport = await page.evaluate(() => ({ width: innerWidth, height: innerHeight }));
    assert.ok(detailsBounds.x >= 0 && detailsBounds.x + detailsBounds.width <= viewport.width);
    assert.ok(detailsBounds.y >= 0 && detailsBounds.y + detailsBounds.height <= viewport.height);
    assert.ok(detailsBounds.height <= 90, "details remain compact");
    const placement = await details.getAttribute("data-placement");
    const panelGap =
      placement === "below"
        ? detailsBounds.y - (rowBounds.y + rowBounds.height)
        : rowBounds.y - (detailsBounds.y + detailsBounds.height);
    // The rotated 8px connector extends about 5.7px beyond the panel edge.
    const rowGap = panelGap - 4 * Math.SQRT2;
    assert.ok(
      Math.abs(rowGap) <= 2,
      `connector reaches the model row (gap ${rowGap}px, placement ${placement})`,
    );
    const arrowX = await details.locator(".model-picker-details-hover").evaluate((element) => {
      const style = getComputedStyle(element, "::after");
      return element.getBoundingClientRect().x + Number.parseFloat(style.left);
    });
    const rowCenter = rowBounds.x + rowBounds.width / 2;
    assert.ok(
      Math.abs(arrowX - rowCenter) <= 24,
      `connector points at the model row (${arrowX} vs ${rowCenter})`,
    );
  };

  await assertConnectedAndVisible();

  // Crossing the small connector gap into the details panel must not close it.
  const rowBounds = await row.boundingBox();
  const detailsBounds = await details.boundingBox();
  assert.ok(rowBounds && detailsBounds);
  await page.mouse.move(rowBounds.x + rowBounds.width / 2, rowBounds.y + rowBounds.height / 2);
  await page.mouse.move(
    detailsBounds.x + detailsBounds.width / 2,
    detailsBounds.y + detailsBounds.height / 2,
  );
  await page.waitForTimeout(300);
  await details.waitFor({ state: "visible" });

  await page.setViewportSize({ width: 360, height: 240 });
  await assertConnectedAndVisible();

  // A very short viewport constrains the surface without clipping its scrollable data.
  await page.setViewportSize({ width: 360, height: 60 });
  await page.evaluate(
    () => new Promise((resolve) => requestAnimationFrame(() => requestAnimationFrame(resolve))),
  );
  const shortBounds = await details.boundingBox();
  assert.ok(shortBounds && shortBounds.y >= 0 && shortBounds.y + shortBounds.height <= 60);
  assert.equal(
    await details
      .locator(".model-picker-details-content")
      .evaluate((element) => element.scrollHeight > element.clientHeight),
    true,
  );
});

void test("opens details and hide actions from the row context menu", async () => {
  await page.goto(url());
  await trigger().click();
  await model(/Model A, Provider One/).click({ button: "right" });
  await page.getByRole("menuitem", { name: "Details" }).click();
  const details = page.getByRole("dialog", { name: "Model A details" });
  await details.waitFor();
  assert.equal(await selection().textContent(), "");
  await page.keyboard.press("Escape");
  await details.waitFor({ state: "hidden" });
  await search().press("Shift+F10");
  assert.equal(await hide().isVisible(), true);
  assert.equal(await selection().textContent(), "");
});

void test("long press opens row actions on touch without selecting", async () => {
  await context.close();
  context = await browser.newContext({ viewport: { width: 320, height: 450 }, hasTouch: true });
  context.setDefaultTimeout(4000);
  page = await context.newPage();
  await page.goto(url());
  await trigger().tap();
  const bounds = await model(/Model A, Provider One/).boundingBox();
  assert.ok(bounds);
  const touch = await context.newCDPSession(page);
  const point = { x: bounds.x + bounds.width / 2, y: bounds.y + bounds.height / 2 };
  await touch.send("Input.dispatchTouchEvent", { type: "touchStart", touchPoints: [point] });
  await page.getByRole("menuitem", { name: "Details" }).waitFor();
  await touch.send("Input.dispatchTouchEvent", { type: "touchEnd", touchPoints: [] });
  assert.equal(await selection().textContent(), "");
  assert.equal(await hide().isVisible(), true);
  await page.getByRole("menuitem", { name: "Details" }).tap();
  const details = page.getByRole("dialog", { name: "Model A details" });
  const detailBounds = await details.boundingBox();
  assert.ok(detailBounds && detailBounds.x >= 8 && detailBounds.x + detailBounds.width <= 312);
  await page.keyboard.press("Escape");
  await model(/Model A, Provider One/).click({ button: "right" });
  await hide().tap();
  await hidden().tap();
  const hiddenRow = page.locator(".model-picker-hidden-row");
  const hiddenBounds = await hiddenRow.boundingBox();
  assert.ok(hiddenBounds && hiddenBounds.height >= 38);
  await touch.send("Input.dispatchTouchEvent", {
    type: "touchStart",
    touchPoints: [{ x: hiddenBounds.x + 20, y: hiddenBounds.y + 20 }],
  });
  await page.getByRole("menuitem", { name: "Unhide", exact: true }).waitFor();
  await touch.send("Input.dispatchTouchEvent", { type: "touchCancel", touchPoints: [] });
  await page.getByRole("menuitem", { name: "Unhide", exact: true }).tap();
  await model(/Model A, Provider One/).click();
  assert.equal(await selection().textContent(), "one/model-a");
});

void test("hides one connection's model, synchronizes tabs and restores after reload", async () => {
  await page.goto(url("?second-picker"));
  await trigger().click();
  await model(/Model A, Provider Two/).click();
  const chosen = page.getByRole("button", { name: "Model: Model A · Provider Two" });
  await chosen.click();
  const otherTab = await context.newPage();
  await otherTab.goto(url());
  await otherTab.getByRole("button", { name: "Model: Choose model" }).click();

  await model(/Model A, Provider One/).click({ button: "right" });
  assert.equal(await focused(page.getByRole("menuitem", { name: "Details" })), true);
  await page.keyboard.press("Escape");
  assert.equal(await focused(search()), true);
  assert.equal(await hide().count(), 0);
  await search().press("ContextMenu");
  await hide().press("Enter");
  await model(/Model A, Provider One/, otherTab).waitFor({ state: "detached" });
  assert.equal(await selection().textContent(), "two/model-a");
  assert.equal(await model(/Model A, Provider Two/).getAttribute("aria-selected"), "true");
  await search().fill("model-a");
  assert.equal(await page.getByRole("option").count(), 1);
  assert.equal(await hidden().count(), 0);
  assert.equal(
    await page.getByRole("list", { name: "Hidden models" }).getByRole("listitem").count(),
    1,
  );

  await page.getByRole("button", { name: "Model: Another model" }).click();
  assert.equal(await model(/Model A, Provider One/).count(), 0);
  await page.reload();
  await page.getByRole("button", { name: "Toggle Provider One" }).click();
  await trigger().click();
  assert.equal(await hidden().count(), 0);
  await page.getByRole("button", { name: "Toggle Provider One" }).click();
  await trigger().click();
  assert.equal(await hidden().textContent(), "Hidden models (1)");
  await hidden().click();
  const hiddenRow = page
    .getByRole("list", { name: "Hidden models" })
    .getByRole("listitem")
    .locator("[tabindex]");
  await hiddenRow.click();
  assert.equal(await selection().textContent(), "");
  await hiddenRow.focus();
  assert.equal(await focused(hiddenRow), true);
  await hiddenRow.press("ContextMenu");
  await page.getByRole("menuitem", { name: "Unhide", exact: true }).press("Enter");
  assert.equal(await focused(search()), true);
  assert.equal(await selection().textContent(), "");
  await model(/Model A, Provider One/, otherTab).waitFor();
});

void test("retains selected models and closes interactions when the picker locks", async () => {
  await page.goto(url("?catalog-error"));
  await trigger().click();
  assert.equal(await page.getByText("Catalog unavailable").isVisible(), true);
  await page.getByRole("button", { name: "Retry loading models" }).click();
  assert.equal(await page.getByText("Catalog unavailable").count(), 0);
  await model(/Model C/).click();
  const chosen = page.getByRole("button", { name: "Model: Model C" });
  await chosen.click();
  await search().press("Shift+F10");
  assert.equal(await hide().getAttribute("aria-disabled"), "true");
  await hide().press("Enter");
  assert.equal(await hidden().count(), 0);
  await page
    .getByRole("button", { name: "Toggle lock" })
    .evaluate((element) => (element as HTMLButtonElement).click());
  assert.equal(await chosen.isDisabled(), true);
  assert.equal(await search().count(), 0);
  assert.equal(await hide().count(), 0);
  assert.equal(await selection().textContent(), "two/model-c");
});

void test("searches hidden models by label, provider and raw ID and restores in place", async () => {
  await page.goto(url());
  await trigger().click();

  await model(/Model A, Provider One/).click({ button: "right" });
  await hide().click();
  await model(/Claude Haiku/).click({ button: "right" });
  await hide().click();

  await hidden().click();
  await search().fill("no such model");
  assert.equal(await page.getByText("No models match your search").isVisible(), true);
  assert.equal(await page.getByRole("list", { name: "Hidden models" }).count(), 0);
  await search().fill("");
  assert.equal(await hidden().getAttribute("aria-expanded"), "false");

  await search().fill("20261128");
  assert.equal(await page.getByRole("option").count(), 0);
  assert.equal(await page.getByRole("button", { name: /^Hidden models/ }).count(), 0);
  const hiddenList = page.getByRole("list", { name: "Hidden models" });
  assert.equal(await hiddenList.getByRole("listitem").count(), 1);
  assert.match(
    (await hiddenList.textContent()) ?? "",
    /Claude Haiku 4.5.*claude-haiku-4\.5-20261128/,
  );
  await search().press("Enter");
  assert.equal(await selection().textContent(), "");
  assert.equal(await hiddenList.getByRole("button").count(), 0);
  await hiddenList.getByRole("listitem").locator("[tabindex]").click({ button: "right" });
  await page.getByRole("menuitem", { name: "Unhide", exact: true }).click();
  assert.equal(await selection().textContent(), "");
  assert.equal(await focused(search()), true);
  assert.equal(await model(/Claude Haiku/).count(), 1);
  assert.equal(await page.getByRole("list", { name: "Hidden models" }).count(), 0);

  await search().fill("Model A");
  assert.equal(await page.getByRole("option").count(), 1);
  assert.equal(
    await page.getByRole("list", { name: "Hidden models" }).getByRole("listitem").count(),
    1,
  );
  const visibleLabel = await page.locator(".model-picker-option .model-picker-label").boundingBox();
  const hiddenLabel = await hiddenList.locator(".model-picker-label").boundingBox();
  const hiddenRow = await hiddenList.getByRole("listitem").boundingBox();
  const heading = await page.locator(".model-picker-hidden-heading").boundingBox();
  assert.ok(visibleLabel && hiddenLabel && hiddenRow && heading);
  assert.equal(hiddenLabel.x, visibleLabel.x, "hidden names align with visible model names");
  assert.equal(heading.x + 31, hiddenLabel.x, "heading text shares the name inset");
  assert.equal(heading.height, 24, "search heading stays compact");
  assert.equal(hiddenRow.height, 31, "hidden rows keep the normal row height");
  await search().fill("Provider One");
  assert.equal(await page.getByRole("option").count(), 1);

  assert.equal(
    await page.getByRole("list", { name: "Hidden models" }).getByRole("listitem").count(),
    1,
  );
  await hiddenList.getByRole("listitem").locator("[tabindex]").click({ button: "right" });
  await page.getByRole("menuitem", { name: "Unhide", exact: true }).click();
  assert.equal(await selection().textContent(), "");
  assert.equal(await focused(search()), true);
  assert.equal(await page.getByRole("button", { name: /Restore Model A/ }).count(), 0);
  assert.equal(await page.getByRole("option").count(), 2);
});

void test("keeps Hidden models accessible when the only model is hidden or missing from search", async () => {
  await page.goto(url("?one-model"));
  await trigger().click();
  await model(/Model C/).click({ button: "right" });
  await hide().click();
  assert.equal(await page.getByText("No visible models").isVisible(), true);
  await search().fill("Model C");
  assert.equal(await page.getByText("No models match your search").count(), 0);
  assert.equal(
    await page.getByRole("list", { name: "Hidden models" }).getByRole("listitem").count(),
    1,
  );
  await page
    .getByRole("list", { name: "Hidden models" })
    .getByRole("listitem")
    .locator("[tabindex]")
    .click({ button: "right" });
  await page.getByRole("menuitem", { name: "Unhide", exact: true }).click();
  assert.equal(await model(/Model C/).isVisible(), true);
  assert.equal(await selection().textContent(), "");
});

void test("ignores incompatible preferences and does not hide when storage rejects a write", async () => {
  await page.addInitScript(() => {
    localStorage.setItem(
      "urd.hidden-models",
      '{"version":0,"models":[{"connectionId":"two","modelId":"model-c"}]}',
    );
    Storage.prototype.setItem = () => {
      throw new DOMException("Storage denied", "QuotaExceededError");
    };
  });
  await page.goto(url());
  await trigger().click();
  await model(/Model C/).click({ button: "right" });
  await hide().click();
  assert.equal(await model(/Model C/).isVisible(), true);
  assert.equal(await hidden().count(), 0);
  assert.equal(
    await page.getByText("Could not save hidden models in this browser.").isVisible(),
    true,
  );
});
