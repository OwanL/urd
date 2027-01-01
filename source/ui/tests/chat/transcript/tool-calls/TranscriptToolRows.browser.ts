import assert from "node:assert/strict";
import test from "node:test";
import { afterPaint } from "../../../support/AfterPaint.ts";
import { deferred } from "../../../support/Deferred.ts";
import { viteBrowserFixture } from "../../../support/ViteBrowserFixture.ts";

const fixture = viteBrowserFixture("TranscriptToolRowsFixture");

void test("transcript rows batch drafts, pair subagent results, and keep metrics compact", async (t) => {
  const page = await fixture.newPage(t, { viewport: { width: 320, height: 720 } });
  page.setDefaultTimeout(5_000);
  await page.goto(await fixture.url());
  const drafts = page.locator('[data-tool-row-kind="draft"]');
  const titles = drafts.locator("[data-tool-title]");
  assert.deepEqual(await titles.allTextContents(), ["draft.txt", "navigate to example.com"]);
  await page.getByText("Draft preview text").waitFor();
  assert.deepEqual(
    await drafts.evaluateAll((rows) => rows.map(({ dataset }) => dataset.batchedWithNext)),
    ["true", "false", "false"],
  );
  const saved = page.locator('[data-tool-call-id="call"]');
  assert.equal(await saved.getAttribute("data-batched-with-next"), "true");
  const subagents = page.getByRole("region", { name: "Subagent grouping" });
  assert.deepEqual(await subagents.locator(".subagent-title-text").allTextContents(), [
    "Subagent call",
    "Subagent call",
    "Subagent result",
  ]);
  assert.equal(await subagents.locator('[data-tool-call-id="first-call"]').count(), 1);
  assert.equal(await subagents.locator('[data-tool-call-id="orphan-call"]').count(), 1);

  const browser = page.locator('[data-tool-call-id="browser-call"]');
  await browser.getByRole("button", { name: "Inspect Browser: navigate to example.com" }).waitFor();
  assert.doesNotMatch(await drafts.nth(1).innerText(), /private/);
  assert.equal(await browser.getByRole("img", { name: "Background call" }).count(), 0);
  const failed = page.locator('[data-tool-call-id="failed-click"]');
  assert.deepEqual(await failed.locator(".tool-row-trailing > *").allTextContents(), [
    "10s",
    "Failed",
  ]);
  const background = page.locator('[data-tool-call-id="background-call"]');
  assert.equal(await background.getByRole("img", { name: "Running" }).count(), 0);
  const glyph = background.getByRole("img", { name: "Background call" });
  await glyph.waitFor();
  assert.match(await glyph.locator("+ .tool-row-time").innerText(), /\ds$/);
  const fits = await browser.evaluate((row) => {
    const title = row.querySelector<HTMLElement>(".tool-row-title")!;
    const detail = row.querySelector<HTMLElement>(".tool-row-detail")!;
    const time = row.querySelector<HTMLElement>(".tool-row-time")!;
    return (
      title.scrollWidth <= title.clientWidth &&
      detail.scrollWidth > detail.clientWidth &&
      time.scrollWidth <= time.clientWidth &&
      Math.abs(time.offsetTop - title.offsetTop) < 4
    );
  });
  assert.ok(fits, "the browser title and duration fit while detail clips");
});

void test("late inspection detail keeps keyboard focus visible in a short popup", async (t) => {
  const page = await fixture.newPage(t);
  const pending = deferred<void>();
  t.after(() => pending.resolve());
  await page.route("**/api/sessions/session/tool-calls/request/call?**", async (route) => {
    const full = new URL(route.request().url()).searchParams.get("full") === "true";
    if (full) await pending.promise;
    await route.fulfill({
      json: {
        input: '{"path":"file.txt"}',
        output: full ? `Full output\n${"More lines\n".repeat(80)}` : "Preview",
        truncated: !full,
        projectionFinal: true,
      },
    });
  });
  await page.goto(await fixture.url());
  await page.locator('[data-tool-call-id="call"] .tool-row-icon').focus();
  const card = page.getByRole("dialog", { name: "Tool call details" });
  await card.getByRole("button", { name: "Show more" }).press("Enter");
  await card.getByText("Loading full tool call…").waitFor();
  await page.setViewportSize({ width: 260, height: 190 });
  await afterPaint(page);
  pending.resolve();
  await card.getByText(/Full output/).waitFor();
  await afterPaint(page);
  const button = card.getByRole("button", { name: "Show less" });
  assert.ok(await button.evaluate((element) => element.matches(":focus")));
  const bounds = (await card.boundingBox())!;
  const box = (await button.boundingBox())!;
  assert.ok(box.y >= bounds.y && box.y + box.height <= bounds.y + bounds.height);
});

void test("transcript rows use only exact draft matches when projected labels are absent", async (t) => {
  const page = await fixture.newPage(t);
  await page.goto(await fixture.url("?labels"));
  const row = (entryId: string) =>
    page.locator(`[data-transcript-row="${entryId}"] [data-tool-row-kind="call"]`);
  const title = (entryId: string) => row(entryId).locator("[data-tool-title]");

  await title("missing-label").waitFor();
  assert.equal(await title("missing-label").innerText(), "custom_tool");
  assert.equal(await title("matched-draft").innerText(), "matched-draft.txt");
  assert.equal(await title("stored-label").innerText(), "file.txt");
  assert.equal(await title("empty-label").innerText(), "empty-label.txt");

  for (const entryId of [
    "request-mismatch",
    "execution-mismatch",
    "entry-mismatch",
    "call-mismatch",
    "name-mismatch",
    "discarded",
  ]) {
    assert.equal(await row(entryId).count(), 1, entryId);
    assert.equal(await title(entryId).count(), 0, `${entryId} must not borrow a draft label`);
  }
});
