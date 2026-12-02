import assert from "node:assert/strict";
import test from "node:test";
import { chromium } from "playwright";
import { createServer } from "vite";

void test("working time can be inspected by hover, keyboard or touch", async (t) => {
  const server = await createServer({ server: { port: 0 }, appType: "custom" });
  t.after(() => server.close());
  server.middlewares.use((request, response, next) => {
    const path = request.url?.split("?")[0];
    const fixture =
      path === "/working-time"
        ? "WorkingTimeFixture"
        : path === "/working-time-workspace"
          ? "StreamingTranscriptFixture"
          : null;
    if (!fixture) return next();
    response.setHeader("Content-Type", "text/html");
    response.end(
      `<!doctype html><meta name="viewport" content="width=device-width, initial-scale=1"><script type="module" src="/tests/browser/${fixture}.tsx"></script>`,
    );
  });
  await server.listen();
  const browser = await chromium.launch();
  t.after(() => browser.close());
  const url = `${server.resolvedUrls!.local[0]}working-time`;

  await t.test(
    "hover can cross the gap and pin, and keyboard dismisses one level at a time",
    async () => {
      const page = await browser.newPage();
      await page.clock.install();
      await page.goto(url);
      const time = page.getByRole("button", { name: /Agent working time/ });
      const summary = page.getByRole("dialog", { name: "Working time breakdown" });
      const tools = page.getByRole("button", { name: /Tools 3m/ });
      const detail = page.getByRole("dialog", { name: "Tools timing breakdown" });
      await time.hover();
      await tools.hover();
      await detail.waitFor();
      const parentBox = (await summary.boundingBox())!;
      const detailBox = (await detail.boundingBox())!;
      assert.ok(
        detailBox.x >= parentBox.x + parentBox.width ||
          parentBox.x >= detailBox.x + detailBox.width,
      );
      const destination = { x: detailBox.x + detailBox.width / 2, y: detailBox.y + 30 };
      await page.mouse.move(destination.x, destination.y, { steps: 8 });
      await page.clock.runFor(300);
      await detail.getByText("Overlapping calls count once.").waitFor();
      await tools.focus();
      await page.keyboard.press("Escape");
      await detail.waitFor({ state: "detached" });
      assert.equal(await summary.isVisible(), true);
      assert.equal(await tools.evaluate((element) => document.activeElement === element), true);
      await tools.click();
      await page.mouse.move(0, 0);
      assert.equal(await detail.evaluate((element) => document.activeElement === element), true);
      await page.keyboard.press("Escape");
      await detail.waitFor({ state: "detached" });
      assert.equal(await tools.evaluate((element) => document.activeElement === element), true);
      await page.keyboard.press("ArrowRight");
      await detail.waitFor();
      await page.keyboard.press("ArrowLeft");
      await detail.waitFor({ state: "detached" });
      await page.keyboard.press("Escape");
      await summary.waitFor({ state: "detached" });
      assert.equal(await time.evaluate((element) => document.activeElement === element), true);
      await page.close();
    },
  );

  await t.test(
    "descendant time loads lazily, polls while active, and reports failures",
    async () => {
      const page = await browser.newPage({ viewport: { width: 1280, height: 1000 } });
      let reads = 0;
      let fail = false;
      let empty = false;
      await page.route("**/api/sessions/root/agent-time", async (route) => {
        reads++;
        assert.equal(route.request().headers()["x-urd-client"], "browser");
        if (fail) return route.fulfill({ status: 503, body: "unavailable" });
        if (empty) return route.fulfill({ contentType: "application/json", body: "null" });
        return route.fulfill({
          json: {
            completedMilliseconds: 300000,
            startedAt: null,
            hasUnknownDuration: false,
            breakdown: {
              completed: [
                { category: "model", kind: "reasoning", milliseconds: 180000 },
                { category: "tools", kind: "read", milliseconds: 120000 },
              ],
              active: null,
            },
          },
        });
      });
      await page.goto(`${url}?agents`);
      assert.equal(reads, 0);
      await page.getByRole("button", { name: /Agent working time/ }).click();
      const summary = page.getByRole("dialog", { name: "Working time breakdown" });
      await summary.getByRole("heading", { name: "Agent time" }).waitFor();
      await summary.getByRole("heading", { name: "Wall time" }).waitFor();
      if (process.env.URD_AGENT_TIME_SCREENSHOT)
        await summary.screenshot({ path: process.env.URD_AGENT_TIME_SCREENSHOT });
      const agentSection = summary.locator(".working-time-agent-section");
      await summary.getByRole("button", { name: /Tools 3m/ }).hover();
      const wallDetail = page.getByRole("dialog", { name: "Tools timing breakdown" });
      await wallDetail.waitFor();
      await agentSection.getByRole("button", { name: /Model/ }).click();
      await wallDetail.waitFor({ state: "detached" });
      await page
        .getByRole("dialog", { name: "Model timing breakdown" })
        .getByText("Reasoning")
        .waitFor();
      await page.keyboard.press("Escape");
      fail = true;
      await summary.getByText("Agent time unavailable.").waitFor();
      assert.ok(reads >= 2);
      await page.keyboard.press("Escape");
      await summary.waitFor({ state: "detached" });
      const stopped = reads;
      await page.waitForTimeout(1200);
      assert.equal(reads, stopped);
      fail = false;
      empty = true;
      await page.getByRole("combobox", { name: "Snapshot" }).selectOption("fenced");
      await page.getByRole("button", { name: /Agent working time/ }).click();
      await summary.getByRole("heading", { name: "Working time" }).waitFor();
      await page.waitForTimeout(1200);
      assert.equal(reads, stopped + 1);
      assert.equal(await summary.getByRole("heading", { name: "Agent time" }).count(), 0);
      assert.equal(await summary.getByText("Agent time unavailable.").count(), 0);
      await page.close();
    },
  );

  await t.test("snapshot-only hints refresh timing without rereading the transcript", async () => {
    const page = await browser.newPage();
    await page.goto(`${server.resolvedUrls!.local[0]}working-time-workspace`);
    await page.getByText("Revision 7 · Segment 1 · open").waitFor();
    const time = page.getByRole("button", { name: /Agent working time/ });
    await time.getByText("1m").waitFor();
    // Let initial snapshot and transcript reads settle before recording the baseline.
    await page.evaluate(async () => {
      for (let index = 0; index < 4; index++)
        await new Promise<void>((resolve) => requestAnimationFrame(() => resolve()));
    });
    const before = await page.evaluate(() => ({ ...window.streamingTranscript.reads }));
    await page.evaluate(() => window.streamingTranscript.updateWorkingTime(125_000));
    await time.getByText("2m").waitFor();
    const after = await page.evaluate(() => ({ ...window.streamingTranscript.reads }));
    assert.equal(after.snapshots, before.snapshots + 1);
    assert.equal(after.positions, before.positions);
    assert.equal(after.questions, before.questions);
    assert.equal(await page.getByText("Revision 7 · Segment 1 · open").isVisible(), true);
    await page.close();
  });

  await t.test("touch drilldown replaces the summary and Back restores it", async () => {
    const page = await browser.newPage({
      viewport: { width: 390, height: 660 },
      hasTouch: true,
      isMobile: true,
      forcedColors: "active",
    });
    await page.goto(url);
    await page.getByRole("button", { name: /Agent working time/ }).tap();
    const summaryHeading = page.getByRole("heading", { name: "Working time", exact: true });
    const toolRow = page.getByRole("button", { name: /Tools 3m/ });
    await toolRow.tap();
    await page.getByRole("dialog", { name: "Tools timing breakdown" }).waitFor();
    assert.equal(await summaryHeading.isVisible(), false);
    await page.getByRole("button", { name: "Back to working time" }).tap();
    await summaryHeading.waitFor();
    assert.equal(await toolRow.evaluate((element) => document.activeElement === element), true);
    await page.close();
  });

  await t.test("open live details tick; fencing and older snapshots remain truthful", async () => {
    const page = await browser.newPage();
    await page.clock.install();
    await page.goto(url);
    const time = page.getByRole("button", { name: /Agent working time/ });
    const mode = page.getByRole("combobox", { name: "Snapshot" });
    const summary = page.getByRole("dialog", { name: "Working time breakdown" });
    await time.click();
    assert.deepEqual(await summary.getByRole("listitem").allTextContents(), [
      "Model7m",
      "Tools3m",
      "History compaction1m",
      "Background wait1m",
      "Retry wait<1m",
      "Agent overhead1m",
    ]);
    await summary.getByRole("button", { name: /Model/ }).click();
    const model = page.getByRole("dialog", { name: "Model timing breakdown" });
    await model.getByText("Tool calls & non-text output", { exact: true }).waitFor();
    const before = await model.locator("header > span").innerText();
    await page.clock.runFor(2_000);
    assert.notEqual(await model.locator("header > span").innerText(), before);
    await mode.selectOption("fenced");
    await time.click();
    assert.equal(await time.innerText(), "≥15m");
    await summary.getByText("Interrupted work has unknown duration.").waitFor();
    await mode.selectOption("legacy");
    await time.click();
    await summary.getByText("Breakdown unavailable").waitFor();
    assert.equal(await summary.getByRole("button").count(), 0);
    await mode.selectOption("zero");
    await time.click();
    assert.equal(await time.innerText(), "≥0s");
    assert.equal(await summary.getByRole("listitem").count(), 0);
    await page.close();
  });
});
