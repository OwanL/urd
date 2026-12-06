import assert from "node:assert/strict";
import test from "node:test";
import { chromium } from "playwright";
import { createServer } from "vite";

void test("the edit action follows the prompt, not the empty transcript row", async (t) => {
  const server = await createServer({ server: { port: 0 }, appType: "custom" });
  t.after(() => server.close());
  server.middlewares.use((request, response, next) => {
    if (request.url !== "/editable-message-test") return next();
    response.setHeader("Content-Type", "text/html");
    response.end(
      '<!doctype html><script type="module" src="/tests/browser/EditableMessageFixture.tsx"></script>',
    );
  });
  await server.listen();
  const browser = await chromium.launch();
  t.after(() => browser.close());
  const url = `${server.resolvedUrls!.local[0]}editable-message-test`;
  const page = await browser.newPage({ viewport: { width: 1200, height: 400 } });
  await page.goto(url);
  const prompt = page.locator(".message-user").filter({ hasText: "Example prompt" });
  await prompt.waitFor();
  await t.test("the Markdown paragraph sits evenly inside the bubble", async () => {
    const { top, bottom } = await prompt.evaluate((element) => {
      const bubble = element.getBoundingClientRect();
      const paragraph = element.querySelector("p")!.getBoundingClientRect();
      return { top: paragraph.top - bubble.top, bottom: bubble.bottom - paragraph.bottom };
    });
    assert.equal(bottom, top, "the final paragraph must not add space below the text");
  });
  const bubble = (await prompt.boundingBox())!;
  const edit = page.getByRole("button", { name: "Edit message" });
  const opacity = () => edit.evaluate((button) => getComputedStyle(button).opacity);

  await page.mouse.move(bubble.x / 2, bubble.y + bubble.height / 2);
  assert.equal(await opacity(), "0", "blank row space does not reveal the edit action");
  const action = (await edit.boundingBox())!;
  const x = action.x + action.width / 2;
  const y = action.y + action.height / 2;
  await page.mouse.move(x, y);
  assert.equal(await opacity(), "0", "the hidden action cannot be hit by the pointer");

  await page.mouse.move(x, bubble.y + bubble.height / 2);
  assert.equal(await opacity(), "1");
  await page.mouse.move(x, y, { steps: 10 });
  assert.equal(await opacity(), "1", "the action stays visible while moving onto it");
  await page.mouse.click(x, y);
  await page.getByRole("textbox", { name: "Edit message" }).waitFor();

  await page.keyboard.press("Escape");
  await page.waitForFunction(() => document.activeElement?.textContent === "Edit message");
  assert.equal(await opacity(), "1", "the keyboard-focused action stays visible");
  await page.keyboard.press("Enter");
  await page.getByRole("textbox", { name: "Edit message" }).waitFor();
  await page.getByRole("button", { name: "Toggle row" }).click();
  await page.getByRole("textbox", { name: "Outside editor" }).focus();
  await page.evaluate(() => document.querySelector<HTMLButtonElement>("button")!.click());
  await page.getByRole("textbox", { name: "Edit message" }).waitFor();
  assert.ok(
    await page
      .getByRole("textbox", { name: "Outside editor" })
      .evaluate((element) => element === document.activeElement),
    "remounting an existing draft must not steal focus",
  );
  await page.evaluate(() => {
    [...document.querySelectorAll<HTMLButtonElement>("button")]
      .find((button) => button.textContent === "Cancel")!
      .click();
    document.querySelector<HTMLInputElement>('input[aria-label="Outside editor"]')!.focus();
  });
  await page.waitForTimeout(100);
  assert.ok(
    await page
      .getByRole("textbox", { name: "Outside editor" })
      .evaluate((element) => element === document.activeElement),
    "cancel must not steal focus from a later interaction",
  );

  await edit.focus();
  await edit.press("Enter");
  await page.getByRole("textbox", { name: "Edit message" }).waitFor();
  await page.evaluate(() => {
    document.querySelector<HTMLInputElement>('input[aria-label="Outside editor"]')!.focus();
    [...document.querySelectorAll<HTMLButtonElement>("button")]
      .find((button) => button.textContent === "Cancel")!
      .click();
    (document.activeElement as HTMLElement).blur();
  });
  await page.waitForTimeout(100);
  assert.equal(
    await page.evaluate(() => document.activeElement === document.body),
    true,
    "cancel must not steal focus after a later blur",
  );

  const touch = await browser.newPage({ viewport: { width: 400, height: 400 }, hasTouch: true });
  await touch.goto(url);
  const touchEdit = touch.getByRole("button", { name: "Edit message" });
  assert.equal(await touchEdit.evaluate((button) => getComputedStyle(button).opacity), "1");
  await touchEdit.tap();
  await touch.getByRole("textbox", { name: "Edit message" }).waitFor();
});
