import assert from "node:assert/strict";
import test from "node:test";
import { chromiumFixture } from "../../../support/ChromiumFixture.ts";
import { afterPaint } from "../../../support/AfterPaint.ts";
import { transcriptHostFixture, waitForRun } from "../TranscriptHost.ts";

const chromium = chromiumFixture();
const getHost = transcriptHostFixture();

void test("live table columns settle naturally and stay stable through completion and resize", async (t) => {
  const host = await getHost();
  const session = await host.create();
  const page = await host.browserPage(
    await chromium.newContext(t, { viewport: { width: 760, height: 900 } }),
    session,
  );
  const tableText = [
    "| Job | Calls | P50 | P95 | P99 | Errors |",
    "| --- | ---: | ---: | ---: | ---: | ---: |",
    "| Upload service | 1,245 | 315ms | 680ms | 1,340ms | 3.7% |",
    "| Search engine | 56,728 | 3ms | 58ms | 132ms | 0.1% |",
    "| A much longer background export job with several words | 1,536 | 174ms | 680ms | 1,410ms | 0.3% |",
    "| Delete | 2 | 11ms | 30ms | 75ms | 0.0% |",
  ].join("\n");
  const run = await host.run(session, "Compare the jobs", {
    text: `${tableText}\n\nThe upload service has the highest error rate.`,
    chunkSize: 7,
    delayMs: 18,
  });
  const table = page.getByRole("table").last();
  await table.getByRole("row").nth(2).waitFor();

  const measure = () =>
    table.evaluate((element) => {
      const node = element as HTMLTableElement;
      const widths = [...node.rows[0]!.cells].map((cell) => cell.getBoundingClientRect().width);
      return {
        widths,
        firstHeight: node.rows[1]!.getBoundingClientRect().height,
        layout: getComputedStyle(node).tableLayout,
        continuesBefore: node.dataset.continuesBefore,
        continuesAfter: node.dataset.continuesAfter,
      };
    });
  const settled = await measure();
  assert.equal(settled.continuesBefore, "false");
  assert.equal(settled.continuesAfter, "false");
  assert.equal(settled.layout, "fixed", "live columns should freeze after the first complete row");
  assert.ok(
    Math.max(...settled.widths) > Math.min(...settled.widths) * 1.25,
    "live columns should use natural, non-equal proportions",
  );

  await table.getByRole("row").nth(4).waitFor();
  const growing = await measure();
  for (const [index, width] of growing.widths.entries())
    assert.ok(
      Math.abs(width - settled.widths[index]!) <= 1,
      `column ${index + 1} shifted as later rows arrived`,
    );
  assert.equal(growing.firstHeight, settled.firstHeight, "completed rows should not rewrap");

  await waitForRun(host.client, session, run);
  await afterPaint(page);
  const completed = await measure();
  for (const [index, width] of completed.widths.entries())
    assert.ok(Math.abs(width - growing.widths[index]!) <= 1, "stream completion shifted a column");

  const region = page.getByRole("region", { name: "Table" });
  const calls = region.getByText("56,728", { exact: true });
  const callLines = () => calls.evaluate((element) => element.getClientRects().length);
  for (const width of [390, 335]) {
    await page.setViewportSize({ width, height: 900 });
    await afterPaint(page);
    assert.equal(await callLines(), 1, "a count should not wrap in a narrow viewport");
    assert.ok(await region.evaluate((element) => element.scrollWidth > element.clientWidth));
  }
});
