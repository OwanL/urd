import assert from "node:assert/strict";
import { after, before, test } from "node:test";
import { chromium, type Browser, type Locator, type Page } from "playwright";
import { createServer, type ViteDevServer } from "vite";

let server: ViteDevServer;
let browser: Browser;
let page: Page;

before(async () => {
  server = await createServer({ configFile: false, server: { port: 0 }, appType: "custom" });
  server.middlewares.use((request, response, next) => {
    const path = new URL(request.url ?? "/", "http://localhost").pathname;
    const fixture =
      path === "/focus-model"
        ? "ModelPickerFixture"
        : path === "/focus-composer"
          ? "ComposerSizingFixture"
          : null;
    if (!fixture) return next();
    response.setHeader("Content-Type", "text/html");
    response.end(
      `<!doctype html><script type="module" src="/tests/browser/${fixture}.tsx"></script>`,
    );
  });
  await server.listen();
  browser = await chromium.launch({ headless: true });
  page = await browser.newPage({ viewport: { width: 900, height: 600 } });
});

after(async () => {
  await browser?.close();
  await server?.close();
});

async function checkOutline(locator: Locator, forcedColors: boolean) {
  await locator.evaluate((element) => (element as HTMLElement).blur());
  const before = await locator.boundingBox();
  await locator.focus();
  const result = await locator.evaluate((element) => {
    const style = getComputedStyle(element);
    const sample = document.createElement("span");
    sample.style.color = "Highlight";
    document.body.append(sample);
    const highlight = getComputedStyle(sample).color;
    sample.remove();
    return {
      focused: element.matches(":focus-visible"),
      width: style.outlineWidth,
      style: style.outlineStyle,
      color: style.outlineColor,
      highlight,
    };
  });
  assert.equal(result.focused, true);
  assert.equal(result.style, "solid");
  assert.equal(result.width, forcedColors ? "2px" : "1px");
  assert.equal(result.color, forcedColors ? result.highlight : "rgb(133, 133, 133)");
  assert.deepEqual(await locator.boundingBox(), before, "focus must not shift layout");
}

void test("keyboard focus is visible without layout shift, including forced colors", async () => {
  for (const forcedColors of [false, true]) {
    await page.emulateMedia({ forcedColors: forcedColors ? "active" : "none" });
    await page.goto(`${server.resolvedUrls!.local[0]}focus-model`);
    await page.getByRole("button", { name: "Toggle lock" }).waitFor();
    await page.evaluate(() => {
      document
        .querySelector("main")!
        .insertAdjacentHTML(
          "beforeend",
          '<input aria-label="Test input"><a href="#test">Test link</a>',
        );
    });
    await page.keyboard.press("Tab");
    await checkOutline(page.getByRole("button", { name: "Toggle lock" }), forcedColors);
    await checkOutline(page.getByRole("textbox", { name: "Test input" }), forcedColors);
    await checkOutline(page.getByRole("link", { name: "Test link" }), forcedColors);
    await page.getByRole("button", { name: "Model: Choose model" }).click();
    await checkOutline(page.getByRole("combobox", { name: "Search models" }), forcedColors);
  }
});

void test("focus outline has at least 3:1 contrast against app surfaces", async () => {
  await page.emulateMedia({ forcedColors: "none" });
  await page.goto(`${server.resolvedUrls!.local[0]}focus-model`);
  const trigger = page.getByRole("button", { name: "Model: Choose model" });
  await trigger.focus();
  const colors = await trigger.evaluate((element) => {
    const sample = document.createElement("span");
    document.body.append(sample);
    const surface = (value: string) => {
      sample.style.backgroundColor = value;
      return getComputedStyle(sample).backgroundColor;
    };
    const values = [
      getComputedStyle(element).outlineColor,
      getComputedStyle(document.documentElement).backgroundColor,
      surface("var(--surface-input)"),
      surface("var(--surface-hover)"),
    ];
    sample.remove();
    return values;
  });
  const luminance = (color: string) => {
    const channels = color.match(/\d+/g)?.map(Number);
    assert.equal(channels?.length, 3, `expected RGB color: ${color}`);
    const linear = channels!.map((value) => {
      const channel = value / 255;
      return channel <= 0.04045 ? channel / 12.92 : ((channel + 0.055) / 1.055) ** 2.4;
    });
    return 0.2126 * linear[0]! + 0.7152 * linear[1]! + 0.0722 * linear[2]!;
  };
  const outline = luminance(colors[0]!);
  for (const surface of colors.slice(1)) {
    const background = luminance(surface);
    const ratio = (Math.max(outline, background) + 0.05) / (Math.min(outline, background) + 0.05);
    assert.ok(ratio >= 3, `outline contrast against ${surface}: ${ratio}`);
  }
});

void test("filled setup button has a contrasting focus outline", async () => {
  for (const forcedColors of [false, true]) {
    await page.emulateMedia({ forcedColors: forcedColors ? "active" : "none" });
    await page.goto(`${server.resolvedUrls!.local[0]}focus-model`);
    await page.addStyleTag({ url: "/setup/setup.css" });
    await page.evaluate(() => {
      document.body.insertAdjacentHTML(
        "beforeend",
        '<div class="setup-actions"><button class="setup-primary">Continue</button></div>',
      );
    });
    const button = page.getByRole("button", { name: "Continue" });
    await button.focus();
    const colors = await button.evaluate((element) => {
      const sample = document.createElement("span");
      sample.style.color = "Highlight";
      document.body.append(sample);
      const highlight = getComputedStyle(sample).color;
      sample.remove();
      return { outline: getComputedStyle(element).outlineColor, highlight };
    });
    assert.equal(colors.outline, forcedColors ? colors.highlight : "rgb(20, 20, 20)");
  }
});

void test("composer uses its outer focus border rather than an inner textarea ring", async () => {
  await page.emulateMedia({ forcedColors: "none" });
  await page.goto(`${server.resolvedUrls!.local[0]}focus-composer`);
  await page.addStyleTag({ url: "/base.css" });
  const input = page.getByRole("textbox", { name: "Message" });
  await input.waitFor();
  const composer = page.locator(".composer");
  const before = await composer.boundingBox();
  const border = () => composer.evaluate((element) => getComputedStyle(element).borderColor);
  const unfocused = await border();
  await page.keyboard.press("Tab");
  await input.focus();
  const focus = await input.evaluate((element) => ({
    visible: element.matches(":focus-visible"),
    outline: getComputedStyle(element).outlineStyle,
  }));
  assert.deepEqual(focus, { visible: true, outline: "none" });
  assert.notEqual(await border(), unfocused, "keyboard focus must change the outer border");
  assert.deepEqual(await composer.boundingBox(), before);
});
