import assert from "node:assert/strict";
import test from "node:test";
import { chromium } from "playwright";
import { createServer } from "vite";

interface FinishedWorkFixture {
  requests: string[];
  bodies: string[];
  failNextPosition: boolean;
}

declare global {
  interface Window {
    finishedWorkFixture: FinishedWorkFixture;
  }
}

void test(
  "finished work is projected, inspectable and stable across virtual windows",
  { timeout: 30000 },
  async (t) => {
    const server = await createServer({
      configFile: false,
      optimizeDeps: { noDiscovery: true },
      server: { port: 0 },
    });
    t.after(() => server.close());
    await server.listen();
    const browser = await chromium.launch();
    t.after(() => browser.close());
    const page = await browser.newPage({
      viewport: { width: 900, height: 600 },
      reducedMotion: "reduce",
    });
    await page.goto(`${server.resolvedUrls!.local[0]}tests/browser/finished-work.html`);
    const trigger = page.locator('[data-work-trigger="execution-work"]');
    const answer = page.getByText("Final answer");
    await trigger.waitFor();
    await answer.waitFor();
    assert.equal(await trigger.getAttribute("aria-expanded"), "false");
    assert.equal(await page.locator(".tool-row").count(), 0);
    assert.equal(
      await trigger.locator(".icon").evaluate((node) => getComputedStyle(node).transitionDuration),
      "0s",
    );
    assert.ok(
      !(await page.evaluate(() => window.finishedWorkFixture.bodies.includes("reasoning"))),
      "collapsed work does not mount its body",
    );
    const initial = await page.evaluate(() => window.finishedWorkFixture.requests.slice());
    assert.ok(
      initial.some(
        (request) => new URL(request, page.url()).searchParams.get("foldWork") === "true",
      ),
      `fold requested: ${initial}`,
    );

    const before = await trigger.boundingBox();
    await page.evaluate(() => (window.finishedWorkFixture.failNextPosition = true));
    await trigger.click();
    await page.getByRole("button", { name: "Retry", exact: true }).waitFor();
    assert.equal(await trigger.getAttribute("aria-expanded"), "false");
    await trigger.click();
    await page.waitForFunction(
      () =>
        document
          .querySelector('[data-work-trigger="execution-work"]')
          ?.getAttribute("aria-expanded") === "true",
      undefined,
      { timeout: 5000 },
    );
    await page.getByText("Work reasoning").waitFor();
    const after = await trigger.boundingBox();
    assert.ok(
      before && after && Math.abs(before.y - after.y) < 4,
      `opener moved on expansion: ${JSON.stringify({ before, after })}`,
    );
    assert.ok(
      await page.evaluate(() =>
        window.finishedWorkFixture.requests.some(
          (request) =>
            new URL(request, location.origin).searchParams.get("openWork") === "execution-work",
        ),
      ),
    );
    const icon = page.locator(".tool-row-icon").first();
    await icon.hover();
    // Active tools inspect after 300 ms. A settled tool must stay quiet past that deadline.
    await page.waitForTimeout(400);
    assert.equal(await page.getByRole("dialog", { name: "Tool call details" }).count(), 0);
    assert.equal(
      await page.evaluate(() =>
        window.finishedWorkFixture.requests.some((url) => url.includes("/tool-calls/")),
      ),
      false,
    );
    const hoverStyle = await icon.evaluate((node) => ({
      background: getComputedStyle(node).backgroundColor,
      color: getComputedStyle(node).color,
    }));
    await page.mouse.move(1, 1);
    const restingStyle = await icon.evaluate((node) => ({
      background: getComputedStyle(node).backgroundColor,
      color: getComputedStyle(node).color,
    }));
    assert.deepEqual(hoverStyle, restingStyle, "finished tool icon hover remains quiet");
    await icon.click();
    await page.getByText("Fixture inspection input").waitFor();
    await page.keyboard.press("Escape");

    const port = page.getByRole("region", { name: "Conversation" });
    await port.evaluate((node) => {
      node.scrollTop = (node.scrollHeight - node.clientHeight) * 0.5;
    });
    await page.waitForFunction(() =>
      [...document.querySelectorAll<HTMLElement>("[data-entry-rank]")].some(
        (node) => Number(node.dataset.entryRank) > 50,
      ),
    );
    await page.waitForFunction(
      () => {
        const opener = document.querySelector('[data-work-trigger="execution-work"]');
        const port = document.querySelector(".transcript-virtual");
        return (
          !!opener &&
          !!port &&
          Math.abs(opener.getBoundingClientRect().top - port.getBoundingClientRect().top) < 5
        );
      },
      undefined,
      { timeout: 5000 },
    );
    assert.ok(
      await page.evaluate(
        () =>
          window.finishedWorkFixture.requests.filter((request) => request.includes("/positions/"))
            .length > 2,
      ),
      "long work spans position windows",
    );
    const readingPosition = () =>
      page.evaluate(() => {
        const port = document.querySelector<HTMLElement>(".transcript-virtual")!;
        const top = port.getBoundingClientRect().top;
        const row = [...port.querySelectorAll<HTMLElement>("[data-entry-key]")].find((node) => {
          const bounds = node.getBoundingClientRect();
          return bounds.top <= top + 46 && bounds.bottom > top + 46;
        });
        return row
          ? { key: row.dataset.entryKey, offset: row.getBoundingClientRect().top - top }
          : null;
      });
    const readingBefore = await readingPosition();
    assert.ok(readingBefore?.key);
    await page.getByRole("button", { name: "Evict chat" }).click();
    await page.getByRole("button", { name: "Remount chat" }).click();
    await trigger.waitFor();
    assert.equal(await trigger.getAttribute("aria-expanded"), "true");
    const readingAfter = await readingPosition();
    assert.equal(readingAfter?.key, readingBefore.key);
    assert.ok(
      Math.abs(readingAfter.offset - readingBefore.offset) < 4,
      `remounted at ${readingAfter.offset}, was ${readingBefore.offset}`,
    );
    await trigger.focus();
    await page.keyboard.press("Enter");
    await page.waitForFunction(
      () =>
        document
          .querySelector('[data-work-trigger="execution-work"]')
          ?.getAttribute("aria-expanded") === "false",
    );
    await answer.waitFor();
    await page.getByRole("button", { name: "Evict chat" }).click();
    await page.getByRole("button", { name: "Remount chat" }).click();
    await trigger.waitFor();
    assert.equal(await trigger.getAttribute("aria-expanded"), "false");
    await trigger.focus();
    await page.keyboard.press("Space");
    await page.waitForFunction(
      () =>
        document
          .querySelector('[data-work-trigger="execution-work"]')
          ?.getAttribute("aria-expanded") === "true",
    );
  },
);
