import assert from "node:assert/strict";
import test from "node:test";
import { afterPaint } from "../../support/AfterPaint.ts";
import { chromiumFixture } from "../../support/ChromiumFixture.ts";
import { deferred } from "../../support/Deferred.ts";
import { transcriptPort } from "../transcript/TranscriptFrames.ts";
import { transcriptHostFixture } from "../transcript/TranscriptHost.ts";

const chromium = chromiumFixture();
const getHost = transcriptHostFixture();

void test(
  "a long queued input stays operable while the assistant is busy",
  { timeout: 20_000 },
  async (t) => {
    const host = await getHost();
    const id = await host.create();
    const held = host.model.enqueueHeld({ text: "Done" });
    const pending = deferred<void>();
    t.after(() => {
      pending.resolve();
      held.release();
    });
    await host.run(id, "List the trails");
    await held.requested;
    const page = await host.browserPage(
      await chromium.newContext(t, { viewport: { width: 320, height: 640 } }),
      id,
    );
    await page.getByText("Waiting for model").waitFor();
    const field = page.getByRole("textbox", { name: "Message" });
    await field.fill("Please check the path conditions along the river.\n".repeat(32));
    await field.press("Enter");
    await page.getByRole("button", { name: "Expand input preview" }).press("Enter");
    const collapse = page.getByRole("button", { name: "Collapse input preview" });
    await collapse.waitFor();
    await afterPaint(page);
    const queue = page.getByRole("region", { name: "Queued inputs" });
    await queue.getByRole("button", { name: "Clear queue" }).waitFor();
    assert.doesNotMatch(await queue.innerText(), /Queued ·/);
    const preview = queue.locator(".chat-pending-input-preview");
    const layout = await collapse.evaluate((button, selector) => {
      const port = button.closest(selector)!.getBoundingClientRect();
      const control = button.getBoundingClientRect();
      const text = button
        .closest(".chat-pending-input")!
        .querySelector(".chat-pending-input-preview")!;
      return {
        visible: control.top >= port.top && control.bottom <= port.bottom,
        bounded: text.clientHeight <= Math.ceil(port.height * 0.4),
        scrollable: text.scrollTop === 0 && text.scrollHeight > text.clientHeight,
      };
    }, transcriptPort);
    assert.deepEqual(layout, { visible: true, bounded: true, scrollable: true });
    await preview.press("End");
    await page.waitForFunction(
      () => document.querySelector(".chat-pending-input-preview")!.scrollTop > 0,
    );
    await collapse.press("Enter");
    await page.getByRole("button", { name: "Expand input preview" }).waitFor();
    assert.equal(
      await preview.evaluate((el) => el.scrollTop),
      0,
      "collapse shows the first line again",
    );

    const post = deferred<void>();
    t.after(() => post.resolve());
    await page.route(`**/api/sessions/${id}/prompt-queue`, async (route) => {
      if (route.request().method() === "POST") await post.promise;
      await route.fallback();
    });
    await field.fill("And the bridges");
    await field.press("Enter");
    await afterPaint(page);
    assert.equal(await field.inputValue(), "");
    assert.equal(await preview.count(), 2, "display the second input before acceptance");
    assert.equal(await preview.last().innerText(), "And the bridges");
    assert.equal(await queue.getByRole("button", { name: /Remove queued input/ }).count(), 1);
    post.resolve();
    await page.getByRole("button", { name: "Remove queued input: And the bridges" }).waitFor();
    const bubbles = await queue.locator(".chat-pending-input").evaluateAll((items) =>
      items.map((item) => {
        const { top, bottom, width } = item.getBoundingClientRect();
        return { top, bottom, width };
      }),
    );
    assert.equal(bubbles.length, 2);
    assert.ok(bubbles[0]!.bottom < bubbles[1]!.top && bubbles[1]!.width < bubbles[0]!.width);
    await page.route(`**/api/sessions/${id}/prompt-queue/*`, async (route) => {
      await pending.promise;
      await route.continue();
    });
    await page.getByRole("button", { name: /Remove queued input: Please/ }).press("Enter");
    await page.getByText("Removing…").waitFor();
    assert.ok(await field.evaluate((el) => el.matches(":focus")));
    pending.resolve();
    await page.getByText("Removing…").waitFor({ state: "detached" });
    assert.ok(await field.evaluate((el) => el.matches(":focus")));
    assert.equal(await preview.innerText(), "And the bridges");
  },
);
