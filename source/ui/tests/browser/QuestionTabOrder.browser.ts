import assert from "node:assert/strict";
import test from "node:test";
import type { Page } from "playwright";
import { changeTabLayout, type WorkspaceTabChange } from "../../workspace/WorkspaceTabs.ts";
import { chatId, startMembershipHost } from "./WorkspaceMembershipHost.ts";

const tab = (page: Page, id: string) => page.locator(`#tab-${id}`);
const stripOrder = (page: Page) =>
  page
    .locator(".chat-tabs [role=tab]")
    .evaluateAll((tabs) => tabs.map((element) => element.id.slice(4)));

void test(
  "live questions lead the unpinned strip without changing the draft or saved positions",
  { timeout: 20_000 },
  async (t) => {
    const working = chatId(1);
    const pinned = chatId(2);
    const idle = chatId(3);
    const first = chatId(4);
    const second = chatId(5);
    const host = await startMembershipHost(t, [working, pinned, idle, first, second]);
    host.pin(pinned);
    host.status(working, "running");
    host.status(first, "running");
    const { page, url } = await host.view(working);
    const active = page.locator(`.working-tab-slot #tab-${working}[aria-selected=true]`);
    const composer = page.getByRole("textbox", { name: "Message" });
    await page.goto(url);
    await active.waitFor();
    await tab(page, idle).waitFor();
    await tab(page, second).waitFor();
    assert.deepEqual(await stripOrder(page), [pinned, idle, second]);
    await composer.fill("Keep this draft");

    host.status(second, "waiting", true);
    await tab(page, second).locator(".tab-question-marker").waitFor();
    assert.deepEqual(await stripOrder(page), [pinned, second, idle]);
    host.status(first, "waiting", true);
    await tab(page, first).locator(".tab-question-marker").waitFor();
    assert.deepEqual(await stripOrder(page), [pinned, first, second, idle]);
    assert.equal(await active.count(), 1);
    assert.equal(await composer.evaluate((element) => element.matches(":focus")), true);
    assert.equal(await composer.inputValue(), "Keep this draft");

    host.status(first, "idle");
    await tab(page, first).locator(".tab-question-marker").waitFor({ state: "detached" });
    assert.deepEqual(await stripOrder(page), [pinned, second, idle, first]);
    await tab(page, second).focus();
    host.status(second, "idle");
    await tab(page, second).locator(".tab-question-marker").waitFor({ state: "detached" });
    assert.deepEqual(await stripOrder(page), [pinned, idle, first, second]);
    assert.equal(await tab(page, second).evaluate((element) => element.matches(":focus")), true);
    assert.equal(await composer.inputValue(), "Keep this draft");
  },
);

for (const input of ["keyboard", "drag"] as const) {
  void test(
    `${input} reordering stays within the question group and uses saved anchors`,
    { timeout: 20_000 },
    async (t) => {
      const idle = chatId(1);
      const first = chatId(2);
      const middle = chatId(3);
      const second = chatId(4);
      const last = chatId(5);
      const tabs = [idle, first, middle, second, last];
      const host = await startMembershipHost(t, tabs);
      const { page, url } = await host.view(idle);
      const moves: WorkspaceTabChange[] = [];
      await page.route("**/api/workspace/tabs", async (route) => {
        if (route.request().method() !== "POST") return route.continue();
        const { revision, ...change } = route.request().postDataJSON() as {
          revision: number;
        } & WorkspaceTabChange;
        moves.push(change);
        const updated = changeTabLayout({ revision, tabs, pinnedCount: 0 }, change);
        await route.fulfill({ json: { ...updated, revision: revision + 1 } });
      });
      await page.emulateMedia({ reducedMotion: "no-preference" });
      await page.goto(url);
      await tab(page, last).waitFor();
      assert.deepEqual(await stripOrder(page), tabs);
      if (input === "drag") {
        // Keep any travel in its starting slots so this gesture doesn't race the animation clock.
        await page.evaluate(() => {
          const animate = Element.prototype.animate;
          Element.prototype.animate = function (frames, options) {
            const animation = animate.call(this, frames, options);
            if (this.matches(".chat-tabs .chat-tab")) {
              animation.pause();
              animation.currentTime = 0;
            }
            return animation;
          };
        });
      }
      host.status(first, "waiting", true);
      host.status(second, "waiting", true);
      await tab(page, first).locator(".tab-question-marker").waitFor();
      await tab(page, second).locator(".tab-question-marker").waitFor();
      assert.deepEqual(await stripOrder(page), [first, second, idle, middle, last]);

      const drag = async (from: string, to: string) => {
        const start = (await tab(page, from).boundingBox())!;
        const end = (await tab(page, to).boundingBox())!;
        const y = start.y + start.height / 2;
        await page.mouse.move(start.x + start.width / 2, y);
        await page.mouse.down();
        await page.mouse.move(end.x + end.width / 2, y, { steps: 10 });
        await page.mouse.up();
      };

      // Neither direction crosses between the waiting and regular groups.
      if (input === "keyboard") {
        await tab(page, idle).press("Alt+Shift+ArrowLeft");
        await tab(page, second).press("Alt+Shift+ArrowRight");
      } else {
        await drag(second, idle);
        await drag(idle, first);
      }
      assert.deepEqual(await stripOrder(page), [first, second, idle, middle, last]);
      const saved = page.waitForResponse(
        (response) =>
          response.url().endsWith("/api/workspace/tabs") && response.request().method() === "POST",
      );
      if (input === "keyboard") await tab(page, first).press("Alt+Shift+ArrowRight");
      else await drag(first, idle);
      await saved;
      assert.deepEqual(moves, [{ sessionId: first, beforeId: last }]);
      assert.deepEqual(await stripOrder(page), [second, first, idle, middle, last]);

      host.status(first, "idle");
      host.status(second, "idle");
      await tab(page, first).locator(".tab-question-marker").waitFor({ state: "detached" });
      await tab(page, second).locator(".tab-question-marker").waitFor({ state: "detached" });
      assert.deepEqual(await stripOrder(page), [idle, middle, second, first, last]);
    },
  );
}
