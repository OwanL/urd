import assert from "node:assert/strict";
import test from "node:test";
import { chromium } from "playwright";
import { createServer } from "vite";

void test("tab motion follows projection changes without disturbing the transcript", async (t) => {
  const server = await createServer({ server: { port: 0 }, appType: "custom" });
  t.after(() => server.close());
  server.middlewares.use((request, response, next) => {
    if (request.url !== "/tab-motion-test") return next();
    response.setHeader("Content-Type", "text/html");
    response.end(
      '<!doctype html><script type="module" src="/tests/browser/TabMotionFixture.tsx"></script>',
    );
  });
  await server.listen();
  const browser = await chromium.launch();
  t.after(() => browser.close());
  const page = await browser.newPage({ viewport: { width: 1200, height: 500 } });
  const url = `${server.resolvedUrls!.local[0]}tab-motion-test`;

  for (const reducedMotion of ["no-preference", "reduce"] as const) {
    await t.test(reducedMotion, async () => {
      await page.emulateMedia({ reducedMotion });
      await page.goto(url);
      // Hold WAAPI animations so their presence and interruption do not depend on timing.
      await page.evaluate(() => {
        const animate = Element.prototype.animate;
        Element.prototype.animate = function (frames, options) {
          const animation = animate.call(this, frames, options);
          animation.pause();
          return animation;
        };
      });
      const first = page.getByRole("tab", { name: "Chat a" });
      const second = page.getByRole("tab", { name: "Chat b" });
      await second.click();
      assert.equal(await second.evaluate((element) => element === document.activeElement), true);
      assert.equal(
        await page
          .locator('[data-tab-id="b"]')
          .evaluate((element) => element.getAnimations().length > 0),
        reducedMotion === "no-preference",
      );
      await first.click();
      assert.equal(await first.getAttribute("aria-selected"), "true");
      assert.equal(
        await page
          .locator('[data-tab-id="b"]')
          .evaluate((element) => element.getAnimations().length),
        0,
      );
      assert.equal(await first.evaluate((element) => element === document.activeElement), true);

      const transcript = page.locator("#transcript");
      await transcript.evaluate((element) => {
        element.scrollTop = 150;
        element.focus();
      });
      const scrollTop = await transcript.evaluate((element) => element.scrollTop);
      const action = async (id: string) =>
        page.locator(`#${id}`).evaluate((button: HTMLButtonElement) => button.click());
      const expectTranscript = async () => {
        assert.equal(
          await transcript.evaluate((element) => element === document.activeElement),
          true,
        );
        assert.equal(await transcript.evaluate((element) => element.scrollTop), scrollTop);
        assert.equal(await transcript.textContent(), "Transcript remains unchanged");
      };
      const animated = async (selector: string) =>
        page.locator(selector).evaluate((element) => element.getAnimations().length > 0);
      const motion = reducedMotion === "no-preference";

      await action("add");
      await page.getByRole("tab", { name: "Chat d", selected: true }).waitFor();
      assert.equal(await animated('[data-tab-id="d"]'), motion);
      await expectTranscript();

      await action("dock");
      await page.locator('.working-tab-slot [data-tab-id="c"]').waitFor();
      assert.equal(await animated('.working-tab-slot [data-tab-id="c"]'), motion);
      await expectTranscript();

      await action("background");
      await page.locator('.chat-tabs [data-tab-id="b"]').waitFor({ state: "detached" });
      const preview = page.locator(".chat-tab-departure");
      assert.equal(await preview.count(), motion ? 1 : 0);
      if (motion) {
        assert.equal(await preview.getAttribute("aria-hidden"), "true");
        assert.equal(await preview.evaluate((element: HTMLElement) => element.inert), true);
        assert.equal(await preview.locator("[id]").count(), 0);
        assert.equal(await page.getByRole("tab", { name: "Chat b" }).count(), 0);
      }
      await expectTranscript();

      // Return while the outgoing preview is held: it must not leave a duplicate decoration.
      await action("return");
      await page.locator('.chat-tabs [data-tab-id="b"]').waitFor();
      assert.equal(await preview.count(), 0);
      assert.equal(await animated('.chat-tabs [data-tab-id="b"]'), motion);
      await expectTranscript();

      await action("swap");
      await page.locator('.working-tab-slot [data-tab-id="a"]').waitFor();
      assert.equal(await page.getByRole("tab", { name: "Chat a", selected: true }).count(), 1);
      assert.equal(await animated('.working-tab-slot [data-tab-id="a"]'), motion);
      await expectTranscript();
    });
  }
});
