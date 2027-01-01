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
  "queued inputs stay visible and operable while the assistant is busy",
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
    const firstPost = deferred<void>();
    t.after(() => firstPost.resolve());
    await page.route(`**/api/sessions/${id}/prompt-queue`, async (route) => {
      if (route.request().method() === "POST") await firstPost.promise;
      await route.fallback();
    });
    const queue = page.getByRole("region", { name: "Queued inputs" });
    const preview = queue.locator(".chat-pending-input-preview");
    await field.fill("What about the bridge?");
    await field.press("Enter");
    const insideClip = (confirmed: boolean) =>
      preview.evaluate(async (element, confirmed) => {
        const clip = element.closest<HTMLElement>("[data-live-height-tail]")!;
        // Compare the settled preview with the very start of any confirmation animation.
        for (const motion of clip.getAnimations()) {
          if (confirmed) motion.currentTime = 0;
          else await motion.finished.catch(() => {});
        }
        const text = element.getBoundingClientRect();
        const bounds = clip.getBoundingClientRect();
        return text.top >= bounds.top && text.bottom <= bounds.bottom;
      }, confirmed);
    assert.ok(await insideClip(false), "the first preview starts inside the live-height clip");
    firstPost.resolve();
    const remove = queue.getByRole("button", {
      name: "Remove queued input: What about the bridge?",
    });
    await remove.waitFor();
    assert.ok(await insideClip(true), "showing the queue controls must not clip the preview");
    await remove.click();
    await preview.waitFor({ state: "detached" });

    await field.fill("Please check the path conditions along the river.\n".repeat(32));
    await field.press("Enter");
    const removeFirst = queue.getByRole("button", { name: /Remove queued input: Please/ });
    await removeFirst.waitFor();
    const expand = queue.getByRole("button", { name: "Expand input preview" });
    const collapse = queue.getByRole("button", { name: "Collapse input preview" });
    // Pause at creation so even a busy test worker sees the intermediate layout.
    await preview.evaluate((node) => {
      const animate = node.animate.bind(node);
      node.animate = (frames, options) => {
        const motion = animate(frames, options);
        motion.pause();
        return motion;
      };
    });
    const closed = (await queue.locator(".chat-pending-input").boundingBox())!.height;
    const checkResize = async (opening: boolean) => {
      const toggle = opening ? collapse : expand;
      await toggle.waitFor();
      const heights = await preview.evaluate((node) => {
        const [motion] = node.getAnimations();
        if (!motion) return null;
        const duration = Number(motion.effect!.getTiming().duration);
        const heights = [0, duration / 2, duration].map((time) => {
          motion.currentTime = time;
          return node.closest(".chat-pending-input")!.getBoundingClientRect().height;
        });
        motion.finish();
        return heights;
      });
      assert.ok(heights, "resize the bubble itself rather than clipping the whole queue");
      const [small, middle, large] = opening ? heights : heights.reverse();
      assert.equal(small, closed, "stacking the buttons must not force a taller first frame");
      assert.ok(small < middle! && middle! < large!);
      assert.ok(await toggle.evaluate((node) => node.matches(":focus")));
    };
    await expand.press("Enter");
    await checkResize(true);
    assert.doesNotMatch(await queue.innerText(), /Queued ·/);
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
    await collapse.click();
    await checkResize(false);
    assert.equal(
      await preview.evaluate((el) => el.scrollTop),
      0,
      "collapse shows the first line again",
    );

    await page.evaluate(() => document.documentElement.setAttribute("data-reduced-motion", ""));
    await expand.press("Enter");
    await collapse.waitFor();
    assert.equal(await preview.evaluate((node) => node.getAnimations().length), 0);
    await collapse.press("Enter");
    await expand.waitFor();
    await page.evaluate(() => document.documentElement.removeAttribute("data-reduced-motion"));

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
    await queue.getByRole("button", { name: "Remove queued input: And the bridges" }).waitFor();
    assert.equal(await queue.getByRole("button", { name: /Clear.*queue/ }).count(), 0);
    assert.equal(await queue.locator(".chat-pending-inputs-label").count(), 0);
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
    await removeFirst.press("Enter");
    await page.getByText("Removing…").waitFor();
    assert.ok(await field.evaluate((el) => el.matches(":focus")));
    pending.resolve();
    await page.getByText("Removing…").waitFor({ state: "detached" });
    assert.ok(await field.evaluate((el) => el.matches(":focus")));
    assert.equal(await preview.innerText(), "And the bridges");
  },
);
