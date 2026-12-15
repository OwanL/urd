import assert from "node:assert/strict";
import test from "node:test";
import { deferred } from "../support/Deferred.ts";
import { viteBrowserFixture } from "../support/ViteBrowserFixture.ts";

const fixture = viteBrowserFixture("EditableMessageFixture");

void test("a failed edit read replaces loading with the error and keeps Save disabled", async (t) => {
  const page = await fixture.newPage(t);
  const release = deferred<void>();
  await page.route("**/api/sessions/chat/content?*", async (route) => {
    await release.promise;
    await route.fulfill({ status: 500 });
  });
  await page.goto(await fixture.url("?read"));
  const status = page.getByRole("status");
  try {
    await page.getByRole("button", { name: "Edit message" }).press("Enter");
    await status.filter({ hasText: "Loading message" }).waitFor();
  } finally {
    release.resolve();
  }
  await status.filter({ hasText: "HTTP 500" }).waitFor();
  assert.doesNotMatch(await status.innerText(), /Loading/);
  const draft = page.getByRole("textbox", { name: "Edit message" });
  assert.equal(await draft.isEditable(), false);
  assert.equal(await page.getByRole("button", { name: "Save" }).isDisabled(), true);
});

void test("composition keys leave a valid edit open until Enter saves it once", async (t) => {
  const page = await fixture.newPage(t);
  page.setDefaultTimeout(5_000);
  const saves: string[] = [];
  await page.route("**/api/sessions/chat/message-edits", (route) => {
    const { text, operationId } = route.request().postDataJSON();
    saves.push(text);
    return route.fulfill({
      json: { sessionId: "chat", operationId, historyRevision: 2, executionId: "next" },
    });
  });
  await page.goto(await fixture.url());
  await page.getByRole("button", { name: "Edit message" }).press("Enter");
  const draft = page.getByRole("textbox", { name: "Edit message" });
  await draft.fill("雪");
  assert.equal(await page.getByRole("button", { name: "Save" }).isEnabled(), true);
  const checkKeys = async (marker: KeyboardEventInit) => {
    for (const key of ["Enter", "Escape"]) {
      await draft.dispatchEvent("keydown", { key, ...marker });
      assert.ok(await draft.isVisible(), `${key} must not close the editor`);
      assert.ok(await draft.isEditable(), `${key} must not start saving`);
    }
  };
  await draft.dispatchEvent("compositionstart");
  await checkKeys({});
  await draft.dispatchEvent("compositionend");
  await checkKeys({ isComposing: true });
  await checkKeys({ keyCode: 229 });
  assert.equal(await draft.inputValue(), "雪");
  await draft.press("Shift+Enter");
  assert.equal(await draft.inputValue(), "雪\n");
  await draft.press("Enter");
  await draft.waitFor({ state: "detached" });
  assert.deepEqual(saves, ["雪\n"]);
});

void test("the edit action follows the prompt, not the empty transcript row", async (t) => {
  const url = await fixture.url();
  const page = await fixture.newPage(t, { viewport: { width: 1200, height: 400 } });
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

  const touch = await fixture.newPage(t, { viewport: { width: 400, height: 400 }, hasTouch: true });
  await touch.goto(url);
  const touchEdit = touch.getByRole("button", { name: "Edit message" });
  assert.equal(await touchEdit.evaluate((button) => getComputedStyle(button).opacity), "1");
  await touchEdit.tap();
  await touch.getByRole("textbox", { name: "Edit message" }).waitFor();
});
