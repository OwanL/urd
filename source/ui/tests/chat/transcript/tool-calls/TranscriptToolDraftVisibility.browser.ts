import assert from "node:assert/strict";
import test from "node:test";
import type { Page } from "playwright";
import { viteBrowserFixture } from "../../../support/ViteBrowserFixture.ts";
import { afterPaint } from "../../../support/AfterPaint.ts";

const fixture = viteBrowserFixture("TranscriptToolDraftVisibilityFixture");

async function readingLayout(page: Page) {
  return page.evaluate(() => {
    const port = document.querySelector<HTMLElement>('[role="region"][aria-label="Conversation"]')!;
    const portBounds = port.getBoundingClientRect();
    const row = document.querySelector<HTMLElement>('[data-streaming-draft="b"]')!;
    const context = [...port.querySelectorAll<HTMLElement>("[data-transcript-block]")].find(
      (item) => {
        const bounds = item.getBoundingClientRect();
        return bounds.bottom > portBounds.top && bounds.top < portBounds.bottom;
      },
    );
    if (!context) throw new Error("No visible transcript block");
    return {
      scrollTop: port.scrollTop,
      bTop: row.getBoundingClientRect().top - portBounds.top,
      contextId: context.dataset.transcriptBlock,
      contextTop: context.getBoundingClientRect().top - portBounds.top,
    };
  });
}

void test("a drafted tool keeps its bounded preview until promotion without moving the reader", async (t) => {
  const page = await fixture.newPage(t, {
    viewport: { width: 1000, height: 720 },
    reducedMotion: "reduce",
  });
  page.setDefaultTimeout(5_000);
  await page.goto(await fixture.url());

  const port = page.getByRole("region", { name: "Conversation" });
  const rows = page.locator('[data-tool-row-kind="draft"]');
  const rowA = page.locator('[data-streaming-draft="a"]');
  const rowB = page.locator('[data-streaming-draft="b"]');
  await rowA.getByText("a latest payload", { exact: true }).waitFor();
  await rowB.getByText("b latest payload", { exact: true }).waitFor();

  await port.evaluate((node) => {
    node.scrollTop = Math.max(0, node.scrollHeight - node.clientHeight - 20);
  });
  await page.getByRole("button", { name: "Jump to latest" }).waitFor();
  await afterPaint(page);
  const before = await readingLayout(page);
  assert.ok(before.scrollTop > 0, "the reader is detached from the latest edge");

  const markDrafted = page.getByRole("button", { name: "Mark A drafted" });
  await markDrafted.focus();
  await markDrafted.click();
  await rowA.getByText("Drafted", { exact: true }).waitFor();
  await afterPaint(page);

  await rowA.getByText("a latest payload", { exact: true }).waitFor();
  assert.equal(await rows.count(), 2);
  assert.equal(await rowA.locator(".tool-row-status").innerText(), "Drafted");
  assert.equal(await rowA.locator('[role="img"][aria-label="Running"]').count(), 0);
  assert.equal(await rowA.locator("button").count(), 0, "a draft is not an executable call");
  assert.equal(await rowB.getByText("b latest payload", { exact: true }).count(), 1);

  const after = await readingLayout(page);
  assert.equal(after.bTop, before.bTop, "the next draft stays in place");
  assert.equal(after.contextId, before.contextId);
  assert.equal(after.contextTop, before.contextTop, "the visible reading anchor stays in place");
  assert.equal(after.scrollTop, before.scrollTop, "the detached transcript does not scroll");
  assert.ok(await markDrafted.evaluate((button) => button.matches(":focus")));

  await page.getByRole("button", { name: "Promote A" }).click();
  await rowA.locator(".tool-row-draft-preview").waitFor({ state: "detached" });
  assert.equal(await rowA.getByText("Drafted", { exact: true }).count(), 1);
  await page.getByRole("button", { name: "Retract B" }).click();
  await rowB.waitFor({ state: "detached" });
});
