import assert from "node:assert/strict";
import { describe, test } from "node:test";
import { viteBrowserFixture } from "../../../support/ViteBrowserFixture.ts";
import { focused } from "../../../support/ChromeControlsSupport.ts";

const workingTime = viteBrowserFixture("WorkingTimeFixture", { mobileViewport: true });

void describe("Working time", { concurrency: 3 }, () => {
  void test("working time opens its nested details and only polls descendant time while open", async (t) => {
    const page = await workingTime.newPage(t);
    await page.clock.install();
    let reads = 0;
    let fail = false;
    await page.route("**/api/sessions/root/agent-time", (route) => {
      reads++;
      assert.equal(route.request().headers()["x-urd-client"], "browser");
      return fail
        ? route.fulfill({ status: 503 })
        : route.fulfill({
            json: {
              completedMilliseconds: 300_000,
              startedAt: null,
              hasUnknownDuration: false,
            },
          });
    });
    await page.goto(await workingTime.url("?agents"));
    const time = page.getByRole("button", { name: /Agent working time/ });
    const summary = page.getByRole("dialog", { name: "Working time breakdown" });
    const tools = summary.getByRole("button", { name: /Tools 3m/ });
    const detail = page.getByRole("dialog", { name: "Tools timing breakdown" });
    await time.waitFor();
    await page.clock.fastForward(1_500);
    assert.equal(reads, 0);
    await time.press("Enter");
    await summary.getByRole("heading", { name: "Agent time" }).waitFor();
    await tools.hover();
    await page.clock.fastForward(150);
    await detail.getByText("Overlapping calls count once.").waitFor();
    await tools.press("Escape");
    await detail.waitFor({ state: "detached" });
    assert.equal(await summary.isVisible(), true);
    assert.equal(await focused(tools), true);
    await tools.press("ArrowRight");
    assert.equal(await detail.isVisible(), false);
    await tools.press("Enter");
    await detail.waitFor();
    await page.keyboard.press("Escape");
    await detail.waitFor({ state: "detached" });

    fail = true;
    await page.clock.runFor(1_200);
    await summary.getByText("Agent time unavailable.").waitFor();
    assert.ok(reads >= 2);
    await page.keyboard.press("Escape");
    await summary.waitFor({ state: "detached" });
    assert.equal(await focused(time), true);
    const stopped = reads;
    await page.clock.runFor(1_500);
    assert.equal(reads, stopped);
  });

  void test("touch switches between working time and drilldown and restores focus on Back", async (t) => {
    const page = await workingTime.newPage(t, {
      viewport: { width: 390, height: 660 },
      hasTouch: true,
      isMobile: true,
      forcedColors: "active",
    });
    await page.goto(await workingTime.url());
    await page.getByRole("button", { name: /Agent working time/ }).tap();
    const summary = page.getByRole("heading", { name: "Working time", exact: true });
    const tools = page.getByRole("button", { name: /Tools 3m/ });
    await tools.tap();
    await page.getByRole("dialog", { name: "Tools timing breakdown" }).waitFor();
    assert.equal(await summary.isVisible(), false);
    await page.getByRole("button", { name: "Back to working time" }).tap();
    await summary.waitFor();
    assert.equal(await focused(tools), true);
  });
});
