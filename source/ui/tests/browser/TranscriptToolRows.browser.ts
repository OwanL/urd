import assert from "node:assert/strict";
import test from "node:test";
import { chromium } from "playwright";
import { createServer } from "vite";

void test("transcript tool rows retain drafts and support icon inspection", async (t) => {
  const server = await createServer({
    configFile: false,
    optimizeDeps: { noDiscovery: true },
    server: { port: 0 },
    appType: "custom",
  });
  t.after(() => server.close());
  server.middlewares.use((request, response, next) => {
    if (request.url !== "/transcript-tool-rows") return next();
    response.setHeader("Content-Type", "text/html");
    response.end(
      '<!doctype html><script type="module" src="/tests/browser/TranscriptToolRowsFixture.tsx"></script>',
    );
  });
  await server.listen();
  const browser = await chromium.launch();
  t.after(() => browser.close());
  const page = await browser.newPage();
  const requests: URL[] = [];
  let releasePreview!: () => void;
  const preview = new Promise<void>((resolve) => (releasePreview = resolve));
  t.after(() => releasePreview());
  await page.route("**/api/sessions/session/tool-calls/request/call?**", async (route) => {
    const url = new URL(route.request().url());
    requests.push(url);
    const full = url.searchParams.get("full") === "true";
    if (!full) await preview;
    await route.fulfill({
      json: {
        input: '{"path":"file.txt","check":"Preview arrival grows the card"}',
        output: full ? "Complete output" : "Output prefix",
        truncated: !full,
        projectionFinal: true,
        inputTokens: 3,
        outputTokens: 4,
      },
    });
  });
  await page.goto(`${server.resolvedUrls!.local[0]}transcript-tool-rows`);
  const drafts = page.locator('[data-tool-row-kind="draft"]');
  assert.equal(await drafts.count(), 3);
  assert.deepEqual(
    await drafts.evaluateAll((rows) =>
      rows.map((row) => [
        row.getAttribute("data-batched-with-previous"),
        row.getAttribute("data-batched-with-next"),
      ]),
    ),
    [
      ["true", "true"],
      ["true", "false"],
      ["false", "false"],
    ],
  );
  const saved = page.locator('[data-tool-row-kind="call"][data-tool-call-id="call"]');
  assert.equal(await saved.getAttribute("data-batched-with-next"), "true");
  assert.match(await drafts.nth(0).innerText(), /Drafting/);
  const browserRows = page.locator('[data-tool-name="browser"]');
  assert.deepEqual(await browserRows.locator('[data-tool-icon="browser"]').count(), 2);
  assert.deepEqual(await browserRows.locator("[data-tool-title]").allTextContents(), [
    "navigate to example.com",
    "navigate to example.com",
  ]);
  assert.match(await browserRows.first().innerText(), /example\.com/);
  assert.doesNotMatch(await browserRows.first().innerText(), /private/);
  const narrow = browserRows.last();
  await page.setViewportSize({ width: 360, height: 720 });
  const backgroundRow = page.locator('[data-tool-call-id="background-call"]');
  const background = backgroundRow.getByRole("img", { name: "Background call" });
  assert.equal(await narrow.locator(".tool-row-status").count(), 0);
  assert.equal(await backgroundRow.locator(".tool-row-status").count(), 0);
  assert.equal(await narrow.getByRole("img", { name: "Background call" }).count(), 0);
  assert.equal(await background.count(), 1);
  const glyph = (await background.locator("svg").boundingBox())!;
  assert.equal(glyph.width, 14);
  assert.equal(glyph.height, 14);
  assert.match(await background.locator("+ .tool-row-time").innerText(), /\ds$/);
  await narrow.evaluate((row) => ((row as HTMLElement).style.width = "320px"));
  const layout = await narrow.evaluate((row) => {
    const title = row.querySelector<HTMLElement>(".tool-row-title")!;
    const detail = row.querySelector<HTMLElement>(".tool-row-detail")!;
    const duration = row.querySelector<HTMLElement>(".tool-row-time")!;
    const bounds = [title, detail, duration].map((element) => element.getBoundingClientRect());
    return {
      titleFits: title.scrollWidth <= title.clientWidth,
      detailClips: detail.scrollWidth > detail.clientWidth,
      aligned: bounds.every((box) => Math.abs(box.top - bounds[0]!.top) < 4),
      ordered: bounds[0]!.right <= bounds[1]!.left && bounds[1]!.right <= bounds[2]!.left,
      durationFits:
        duration.scrollWidth <= duration.clientWidth &&
        bounds[2]!.right <= row.getBoundingClientRect().right,
    };
  });
  assert.deepEqual(layout, {
    titleFits: true,
    detailClips: true,
    aligned: true,
    ordered: true,
    durationFits: true,
  });
  assert.equal(
    await narrow.locator(".tool-row-icon").getAttribute("aria-label"),
    "Inspect Browser: navigate to example.com",
  );
  await page.setViewportSize({ width: 1280, height: 720 });
  assert.equal(await drafts.last().locator("[data-tool-title]").count(), 0);
  await page.getByText("Draft preview text").waitFor();
  const subagents = page.getByRole("region", { name: "Subagent grouping" });
  assert.equal(await subagents.locator("[data-subagent-row]").count(), 3);
  assert.equal(await subagents.locator('[data-tool-icon="subagents"]').count(), 3);
  assert.deepEqual(await subagents.locator(".subagent-title-text").allTextContents(), [
    "Subagent call",
    "Subagent call",
    "Subagent result",
  ]);
  assert.equal(await subagents.locator('[data-tool-call-id="first-call"]').count(), 1);
  assert.equal(await subagents.locator('[data-tool-call-id="orphan-call"]').count(), 1);
  assert.match(await drafts.nth(1).innerText(), /Drafted/);
  assert.equal(requests.length, 0);
  const inspect = saved;
  const position = await page.addStyleTag({ content: "body { padding-top: 590px; }" });
  await saved.locator(".tool-row-icon").click();
  const inspection = page.getByRole("dialog", { name: "Tool call details" });
  await inspection.waitFor();
  await page.keyboard.press("Escape");
  await inspection.waitFor({ state: "detached" });
  await saved.locator("[data-tool-title]").click();
  assert.equal(await page.getByRole("dialog", { name: "Tool call details" }).count(), 0);
  await saved.locator(".tool-row-icon").hover();
  await inspection.waitFor();
  assert.equal(await inspect.locator(".tool-row-icon").getAttribute("aria-expanded"), "true");
  assert.equal(await saved.getAttribute("data-inspection-open"), "true");
  const attachment = await inspection.evaluateHandle((card) => {
    const measure = () => {
      const { top, bottom, height } = card.getBoundingClientRect();
      return { top, bottom, height };
    };
    const before = measure();
    const after = new Promise<ReturnType<typeof measure>>((resolve) => {
      const observer = new MutationObserver(() => {
        if (!card.textContent?.includes("Output prefix")) return;
        observer.disconnect();
        resolve(measure());
      });
      observer.observe(card, { childList: true, characterData: true, subtree: true });
    });
    return { before, after };
  });
  releasePreview();
  await page.getByText("Output prefix").waitFor();
  const { before, after } = await attachment.evaluate(async ({ before, after }) => ({
    before,
    after: await after,
  }));
  await attachment.dispose();
  assert.ok(
    after.height > before.height && after.top < before.top,
    `card must grow upward: ${JSON.stringify({ before, after })}`,
  );
  assert.ok(
    Math.abs(after.bottom - before.bottom) <= 1,
    `card lost its attached edge: ${JSON.stringify({ before, after })}`,
  );
  assert.equal(requests[0]?.searchParams.get("expectedHistoryRevision"), "7");
  assert.notEqual(requests[0]?.searchParams.get("full"), "true");
  await inspection.getByRole("button", { name: "Raw" }).click();
  assert.equal(requests.length, 2, "opening Raw must not fetch the full call");
  await page.getByRole("button", { name: "Show more" }).click();
  await inspection.getByText("Complete output").first().waitFor();
  assert.equal(requests[2]?.searchParams.get("full"), "true");
  await page.keyboard.press("Escape");
  await position.evaluate((style) => style.parentNode?.removeChild(style));
  assert.equal(await page.getByRole("button", { name: "File actions: file.txt" }).count(), 0);
  assert.equal(await saved.locator("[data-tool-title]").evaluate((node) => node.tagName), "SPAN");

  await page.mouse.move(1200, 10);
  await page.keyboard.press("Tab");
  const inspectButton = inspect.locator(".tool-row-icon");
  await inspectButton.focus();
  await inspection.waitFor();
  assert.equal(
    await inspectButton.evaluate((node) => node === document.activeElement),
    true,
    "keyboard focus stays on the inspection button",
  );
  const raw = inspection.getByRole("button", { name: "Raw" });
  await page.keyboard.press("Tab");
  assert.equal(
    await raw.evaluate((node) => node === document.activeElement),
    true,
    "Tab enters the card",
  );
  await page.waitForTimeout(300);
  assert.equal(await inspection.count(), 1, "focus inside keeps the inspection open");
  await page.keyboard.press("Escape");
  await inspection.waitFor({ state: "detached" });
  assert.equal(await inspectButton.evaluate((node) => node === document.activeElement), true);
  await inspectButton.blur();
  await inspectButton.click();
  await inspection.waitFor();
  await page.waitForTimeout(300);
  assert.equal(await inspection.count(), 1, "click inspection persists");
  await inspectButton.click();
  await inspection.waitFor({ state: "detached" });

  await page.route("**/api/sessions/session/tool-calls/request/batch-*?**", (route) =>
    route.fulfill({
      json: {
        input: "{}",
        output: "batch output",
        truncated: false,
        projectionFinal: true,
        inputTokens: null,
        outputTokens: null,
      },
    }),
  );
  const firstRow = page.locator('[data-tool-call-id="batch-a"]');
  const secondRow = page.locator('[data-tool-call-id="batch-b"]');
  const firstIcon = firstRow.locator("button.tool-row-icon");
  const secondIcon = secondRow.locator("button.tool-row-icon");
  await secondRow.locator(".tool-row-content").hover();
  await page.waitForTimeout(100);
  assert.equal(await inspection.count(), 0, "hovering row content does not open inspection");
  await secondRow.locator(".tool-row-content").click();
  assert.equal(await inspection.count(), 0, "clicking row content does not open inspection");
  await secondIcon.hover();
  assert.equal(
    await secondRow.getAttribute("data-inspection-open"),
    "true",
    "hovering a tool icon opens inspection immediately",
  );
  await secondIcon.click();
  await firstIcon.hover();
  await page.waitForTimeout(100);
  assert.equal(
    await secondRow.getAttribute("data-inspection-open"),
    "true",
    "hovering another icon does not hijack a clicked inspection",
  );
  assert.equal(await firstRow.getAttribute("data-inspection-open"), null);
  await secondIcon.click();
  await inspection.waitFor({ state: "detached" });
  await secondRow.locator(".tool-row-content").hover();
  await secondIcon.hover();
  assert.equal(await secondRow.getAttribute("data-inspection-open"), "true");
  await firstIcon.hover();
  assert.equal(
    await firstRow.getAttribute("data-inspection-open"),
    "true",
    "hovering another tool icon switches inspection immediately",
  );
  assert.equal(await secondRow.getAttribute("data-inspection-open"), null);
});
