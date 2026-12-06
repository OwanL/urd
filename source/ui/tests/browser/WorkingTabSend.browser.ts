import assert from "node:assert/strict";
import test from "node:test";
import { chromium } from "playwright";
import type { TranscriptWatch } from "../../sessions/transcript/TranscriptProtocol.ts";
import { promptQueuePath, startTranscriptHost } from "./TranscriptHost.ts";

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
      const sendPath = promptQueuePath(id);
      await page.route(`**${sendPath}`, async (route) => {
        if (route.request().method() !== "POST") return route.fallback();
        await gate;
        await route.continue();
      });
      const tab = page.locator(`#tab-${id}`);
      await tab.waitFor();
      const draft = page.getByRole("textbox", { name: "Message" });
      await draft.fill("A message to dock");
      const oldLeft = (await tab.boundingBox())!.x;
      const request = page.waitForRequest(
        (request) => request.method() === "POST" && new URL(request.url()).pathname === sendPath,
      );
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

for (const lines of [1, 5]) {
  void test(`first Send keeps the composer through reveal (${lines} lines)`, async (t) => {
    const host = await startTranscriptHost(t);
    await host.create();
    const existing = await host.create();
    const browser = await chromium.launch();
    t.after(() => browser.close());
    const context = await browser.newContext({ viewport: { width: 1280, height: 800 } });
    const page = await host.browserPage(context, existing);
    const tabs = page.getByRole("tablist", { name: "Chats" });
    await tabs.getByRole("tab", { selected: true }).waitFor();
    const newChat = page.getByRole("button", { name: "New chat", exact: true });
    await newChat.click();
    const local = page.getByRole("region", { name: "New chat", exact: true });
    const draft = local.getByRole("textbox", { name: "Message" });
    const oldInput = await draft.elementHandle();
    await draft.fill(Array.from({ length: lines }, (_, i) => `Line ${i + 1}`).join("\n"));
    if (lines > 1) {
      await page.evaluate(() => {
        const animate = Element.prototype.animate;
        Element.prototype.animate = function (frames, options) {
          const animation = animate.call(this, frames, options);
          if (this instanceof HTMLTextAreaElement && Array.isArray(frames)) {
            const margin = (frames as Keyframe[])[0]?.marginBottom;
            if (margin) {
              this.dataset.spare = String(margin);
              // Reveal in the middle of a shrink, independent of fixture timing.
              if (this.closest('[aria-label="New chat"]')) {
                animation.pause();
                animation.currentTime = 65;
              } else {
                const field = this;
                const form = field.closest("form")!;
                const tops: number[] = [];
                const sample = () => {
                  tops.push(form.getBoundingClientRect().top);
                  if (tops.length < 16) requestAnimationFrame(sample);
                  else field.dataset.revealTops = JSON.stringify(tops);
                };
                requestAnimationFrame(sample);
              }
            }
          }
          return animation;
        };
      });
    }
    let release!: () => void;
    const gate = new Promise<void>((resolve) => {
      release = resolve;
    });
    t.after(release);
    await page.route("**/api/events/*/transcript", async (route) => {
      const watch = route.request().postDataJSON() as TranscriptWatch;
      if (watch.session && watch.session !== existing) await gate;
      await route.continue();
    });
    const receipt = page.waitForResponse("**/api/sessions/*/message-submissions");
    const watch = page.waitForRequest((request) => {
      if (!/\/api\/events\/[^/]+\/transcript$/.test(request.url())) return false;
      const data = request.postDataJSON() as TranscriptWatch;
      return !!data.session && data.session !== existing;
    });
    await draft.press("Enter");
    assert.equal((await (await receipt).json()).acceptance, "accepted");
    const { session } = (await watch).postDataJSON() as TranscriptWatch;
    assert.equal(
      await oldInput!.evaluate((input) => input === document.activeElement),
      true,
      "the accepted draft must keep focus while its replacement is loading",
    );
    assert.equal(await local.getByText("Input accepted", { exact: true }).count(), 0);
    assert.equal(await draft.inputValue(), "");
    assert.equal(await draft.getAttribute("readonly"), "");
    assert.equal(await tabs.getByRole("tab").count(), 2, "no transient ordinary tab");
    const { spare, top } = await draft.evaluate((input) => ({
      spare: parseFloat(getComputedStyle(input).marginBottom),
      top: input.closest("form")!.getBoundingClientRect().top,
    }));
    if (lines > 1) assert.ok(spare > 0, "shrink is still in progress when the transcript arrives");
    else await newChat.focus();
    release();
    const promoted = page.locator(`.working-tab-slot #tab-${session}[aria-selected=true]`);
    await promoted.waitFor();
    const input = page.getByRole("textbox", { name: "Message" });
    if (lines > 1) {
      assert.equal(await input.evaluate((field) => field === document.activeElement), true);
      assert.equal(parseFloat((await input.getAttribute("data-spare")) ?? ""), spare);
      const tops = await page
        .locator("textarea[data-reveal-tops]")
        .evaluate((field) => JSON.parse(field.getAttribute("data-reveal-tops")!) as number[]);
      assert.ok(Math.abs(tops[0]! - top) <= 2, "the incoming composer starts at the visible edge");
      assert.ok(
        tops.every((y, i) => i === 0 || y >= tops[i - 1]! - 1),
        "the shrink never reverses",
      );
    } else {
      assert.equal(
        await newChat.evaluate((button) => button === document.activeElement),
        true,
        "reveal must not override a newer focus target",
      );
    }
    assert.equal(await local.count(), 0);
    assert.equal(await tabs.getByRole("tab").count(), 3);
  });
}
