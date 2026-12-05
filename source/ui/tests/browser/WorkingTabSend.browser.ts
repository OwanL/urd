import assert from "node:assert/strict";
import test from "node:test";
import { chromium } from "playwright";
import { startTranscriptHost } from "./TranscriptHost.ts";

for (const reduced of [false, true]) {
  void test(
    `accepted Send docks the selected tab (reduced motion: ${reduced})`,
    { timeout: 60_000 },
    async (t) => {
      const host = await startTranscriptHost(t);
      await host.create(); // A preceding ordinary tab gives the selected tab a distinct origin.
      const id = await host.create();
      const browser = await chromium.launch();
      t.after(() => browser.close());
      const context = await browser.newContext({
        viewport: { width: 1280, height: 800 },
        reducedMotion: reduced ? "reduce" : "no-preference",
      });
      const page = await host.browserPage(context, id, async (page) => {
        await page.addInitScript(() => {
          const animate = Element.prototype.animate;
          Element.prototype.animate = function (keyframes, options) {
            if (this.classList.contains("chat-tab") && this.closest(".working-tab-slot")) {
              document.documentElement.dataset.docking = JSON.stringify({
                keyframes,
                options,
                left: this.getBoundingClientRect().left,
              });
            }
            return animate.call(this, keyframes, options);
          };
        });
      });
      let release!: () => void;
      const gate = new Promise<void>((resolve) => {
        release = resolve;
      });
      t.after(() => release());
      const sendUrl = `**/api/sessions/${id}/message-submissions`;
      await page.route(sendUrl, async (route) => {
        await gate;
        await route.continue();
      });
      const tab = page.locator(`#tab-${id}`);
      await tab.waitFor();
      const draft = page.getByRole("textbox", { name: "Message" });
      await draft.fill("A message to dock");
      const oldLeft = (await tab.boundingBox())!.x;
      const request = page.waitForRequest(sendUrl);
      await page.getByRole("button", { name: "Send", exact: true }).click();
      await request;
      assert.equal(
        await page.locator(`.working-tab-slot #tab-${id}`).count(),
        0,
        "a pending Send must not dock",
      );
      release();
      await page.locator(`.working-tab-slot #tab-${id}[aria-selected=true]`).waitFor();
      const docking = await page.locator("html").evaluate((html) =>
        html.dataset.docking
          ? (JSON.parse(html.dataset.docking) as {
              keyframes: { translate: string }[];
              options: { duration: number };
              left: number;
            })
          : null,
      );
      if (reduced) assert.equal(docking, null);
      else {
        assert.ok(docking, "the reparented tab slides from its old position");
        assert.equal(docking.options.duration, 160);
        assert.equal(docking.keyframes[1]!.translate, "0px");
        assert.ok(
          Math.abs(parseFloat(docking.keyframes[0]!.translate) + docking.left - oldLeft) <= 1,
        );
      }
    },
  );
}
