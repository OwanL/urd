import assert from "node:assert/strict";
import test, { type TestContext } from "node:test";
import { chromiumFixture } from "../../../support/ChromiumFixture.ts";
import { afterPaint } from "../../../support/AfterPaint.ts";
import { transcriptPort } from "../TranscriptFrames.ts";
import { transcriptHostFixture, waitForRun } from "../TranscriptHost.ts";

const chromium = chromiumFixture();
const getHost = transcriptHostFixture();

async function showTable(t: TestContext, rows: string[], width: number, height: number) {
  const host = await getHost();
  const id = await host.create();
  const run = await host.run(id, "Compare the jobs", { text: rows.join("\n"), chunkSize: 4096 });
  await waitForRun(host.client, id, run);
  const page = await host.browserPage(
    await chromium.newContext(t, { viewport: { width, height } }),
    id,
  );
  await page.getByRole("table").first().waitFor();
  return page;
}

void test("narrow replies keep values together and scroll just the table when needed", async (t) => {
  const page = await showTable(
    t,
    [
      "| Job | Calls | P50 | P95 | P99 | Errors |",
      "| --- | ---: | ---: | ---: | ---: | ---: |",
      "| Upload | 1,245 | 315ms | 680ms | 1,340ms | 3.7% |",
      "| Search | 56,728 | 3ms | 58ms | 132ms | 0.1% |",
      "| Export | 1,536 | 174ms | 680ms | 1,410ms | 0.3% |",
    ],
    390,
    710,
  );
  const region = page.getByRole("region", { name: "Table" });
  const calls = region.getByText("56,728", { exact: true });
  const lines = () => calls.evaluate((text) => text.getClientRects().length);
  assert.equal(await lines(), 1, "a call count should not split across lines");
  assert.ok(await region.evaluate((el) => el.scrollWidth === el.clientWidth));

  await page.setViewportSize({ width: 335, height: 710 });
  await afterPaint(page);
  assert.equal(await lines(), 1);
  assert.ok(await region.evaluate((el) => el.scrollWidth > el.clientWidth));
  assert.ok(await page.locator(transcriptPort).evaluate((el) => el.scrollWidth === el.clientWidth));
  await region.press("ArrowRight");
  await page.waitForFunction(() => document.activeElement!.scrollLeft > 0);
});

void test("columns stay aligned across separately rendered parts of one long table", async (t) => {
  const page = await showTable(
    t,
    [
      "| Job | Calls | P50 | P95 | Errors |",
      "| --- | ---: | ---: | ---: | ---: |",
      ...Array.from(
        { length: 24 },
        (_, i) => `| ${i ? "Job" : "Build dependencies"} | ${i} | 3ms | 1,204ms | 0 |`,
      ),
    ],
    920,
    1300,
  );
  const widths = await page
    .getByRole("table")
    .evaluateAll((tables: HTMLTableElement[]) =>
      tables.map((table) => [...table.rows[0]!.cells].map((cell) => cell.clientWidth)),
    );
  assert.ok(widths.length > 1, "fixture must span multiple blocks");
  for (const row of widths.slice(1)) assert.deepEqual(row, widths[0]);

  await page.setViewportSize({ width: 360, height: 1300 });
  await afterPaint(page);
  const parts = page.getByRole("region", { name: "Table" });
  const value = parts.first().getByText("1,204ms", { exact: true }).first();
  assert.equal(await value.evaluate((el) => el.getClientRects().length), 1);
  await parts.first().evaluate((el) => el.scrollTo(75, 0));
  await afterPaint(page);
  const boxes = await parts.evaluateAll((nodes) =>
    nodes.map((node) => {
      const { top, bottom } = node.getBoundingClientRect();
      return {
        top,
        bottom,
        left: node.scrollLeft,
        scrollbar: getComputedStyle(node).scrollbarWidth,
      };
    }),
  );
  assert.ok(boxes.length > 1);
  for (const [index, box] of boxes.entries()) {
    assert.equal(box.left, 75);
    assert.equal(box.scrollbar !== "none", index === boxes.length - 1);
    if (index)
      assert.ok(Math.abs(box.top - boxes[index - 1]!.bottom) <= 1, "no gap inside the table");
  }
  assert.ok(await page.locator(transcriptPort).evaluate((el) => el.scrollWidth === el.clientWidth));
});
