import assert from "node:assert/strict";
import { test } from "node:test";
import { viteBrowserFixture } from "../../support/ViteBrowserFixture.ts";

const fixture = viteBrowserFixture("QuestionCompactionFixture");

void test("pending-question choice, custom, keyboard, and draft paths work", async (t) => {
  const page = await fixture.newPage(t);
  await page.goto(await fixture.url());
  await page.getByRole("region", { name: "Pending questions" }).waitFor();
  await page.getByRole("button", { name: "Next question" }).click();
  await page.getByRole("button", { name: "Other answer" }).click();
  const editor = page.getByRole("textbox", { name: "Custom answer" });
  await editor.fill("preserved draft");
  await page.getByRole("button", { name: "Previous question" }).click();
  await page.getByRole("button", { name: "Next question" }).click();
  assert.equal(await editor.inputValue(), "preserved draft");
  await editor.press("Enter");
  assert.equal(await page.getByLabel("Answers").innerText(), "custom:preserved draft");
  await page.getByRole("button", { name: "Choice A" }).click();
  assert.equal(
    await page.getByLabel("Answers").innerText(),
    "custom:preserved draft|choice:Choice A",
  );
});

void test("compaction disclosure loads and reveals its summary on demand", async (t) => {
  const page = await fixture.newPage(t);
  await page.goto(await fixture.url());
  const disclosure = page.getByRole("button", { name: "History compacted" });
  assert.equal(await disclosure.getAttribute("aria-expanded"), "false");
  const summary = page.getByText("Earlier discussion established the required behavior.");
  assert.equal(await summary.count(), 0);
  await disclosure.click();
  await page.getByText("Compaction summary did not match this history entry.").waitFor();
  await page.getByRole("button", { name: "Retry read" }).click();
  await summary.waitFor();
  assert.equal(await disclosure.getAttribute("aria-expanded"), "true");
  assert.equal(await page.getByText("20,000 → 5,000 tokens · manual").count(), 1);
  await disclosure.click();
  assert.equal(await summary.count(), 0);
  await disclosure.click();
  await summary.waitFor();
});
