import assert from "node:assert/strict";
import { mkdtemp, rm } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";
import { chromium } from "playwright";
import { createServer } from "vite";

const command = "printf abcdefghijklmnopqrstuvwxyz";
const finalLabel = "printf abcdefg…";

void test("Bash drafts use the shared preview and handoff", async (t) => {
  const cacheDir = await mkdtemp(join(tmpdir(), "urd-bash-streaming-"));
  t.after(() => rm(cacheDir, { recursive: true, force: true }));
  const server = await createServer({
    cacheDir,
    configFile: false,
    optimizeDeps: { noDiscovery: true },
    server: { port: 0 },
  });
  t.after(() => server.close());
  await server.listen();
  const browser = await chromium.launch({ channel: "chromium" });
  t.after(() => browser.close());
  const url = `${server.resolvedUrls!.local[0]}tests/browser/bash-streaming.html`;

  for (const motion of ["no-preference", "reduce"] as const) {
    await t.test(motion, async () => {
      const page = await browser.newPage({ reducedMotion: motion });
      try {
        await page.goto(url);
        const draft = page.locator('[data-streaming-draft="entry"]');
        const panel = draft.locator('.tool-row-draft-preview [data-streaming-field="preview"]');
        await panel.waitFor();
        assert.equal(await panel.innerText(), "printf abcdefgh");
        assert.equal(await draft.locator("[data-tool-title]").innerText(), "Terminal");
        assert.equal(await draft.locator(".tool-row-bash-preview").count(), 0);
        await page.getByRole("button", { name: "Chunk 2" }).click();
        await page.waitForFunction(
          (text) =>
            document.querySelector(
              '[data-streaming-draft="entry"] .tool-row-draft-preview [data-streaming-field="preview"]',
            )?.textContent === text,
          command,
        );
        assert.equal(await draft.locator("[data-tool-title]").innerText(), "Terminal");
        await page.getByRole("button", { name: "Finish arguments" }).click();
        await page.waitForFunction(() =>
          document.querySelector(
            '[data-fixture-stage="drafted"][data-fixture-applied-draft="drafted"]',
          ),
        );
        await draft.locator(".tool-row-draft-preview").waitFor({ state: "detached" });
        assert.equal(await draft.locator("[data-tool-title]").innerText(), "Terminal");

        await page.evaluate(() => {
          const animate = Element.prototype.animate;
          Element.prototype.animate = function (keyframes, options) {
            const animation = animate.call(this, keyframes, options);
            if (this.matches("[data-tool-handoff-outgoing], [data-tool-handoff-incoming]"))
              animation.playbackRate = 0.1;
            return animation;
          };
          const observer = new MutationObserver(() => {
            if (
              document.querySelector("[data-tool-handoff-outgoing], [data-tool-handoff-incoming]")
            )
              document.documentElement.dataset.handoffSeen = "true";
          });
          observer.observe(document.body, { subtree: true, childList: true, attributes: true });
        });
        await page.getByRole("button", { name: "Promote without label" }).click();
        const row = page.locator('[data-transcript-row="entry"] [data-tool-row-kind="call"]');
        await row.waitFor();
        if (motion === "no-preference") {
          const outgoing = page.locator("[data-tool-handoff-outgoing]");
          const incoming = page.locator("[data-tool-handoff-incoming]");
          await outgoing.waitFor();
          await incoming.waitFor();
          assert.equal(await outgoing.getAttribute("aria-hidden"), "true");
          // The animations are slowed to inspect the handoff; finish them rather than
          // waiting for the artificially extended duration before checking cleanup.
          await page
            .locator("[data-tool-handoff-outgoing], [data-tool-handoff-incoming]")
            .evaluateAll((nodes) =>
              nodes.forEach((node) => node.getAnimations().forEach((item) => item.finish())),
            );
          await outgoing.waitFor({ state: "detached" });
          assert.equal(await incoming.count(), 0);
        } else {
          assert.equal(
            await page.evaluate(() => document.documentElement.dataset.handoffSeen),
            undefined,
          );
        }
        assert.equal(await row.getAttribute("data-tool-status"), "running");
        assert.equal(await row.locator("[data-tool-title]").innerText(), command);
        assert.equal(await row.locator(".tool-row-draft-preview").count(), 0);
        assert.equal(
          await page.locator('[data-transcript-row="other"] [data-tool-title]').count(),
          0,
        );
        const args = row.locator(".tool-row-arguments");
        assert.equal(await args.innerText(), " abcdefghijklmnopqrstuvwxyz");
        assert.notEqual(
          await args.evaluate((e) => getComputedStyle(e).color),
          await row.locator("[data-tool-title]").evaluate((e) => getComputedStyle(e).color),
        );
        assert.ok((await row.boundingBox())!.height <= 32, "durable row is compact");
        await page.getByRole("button", { name: "Supply final label" }).click();
        await page.waitForFunction(
          (text) =>
            document.querySelector('[data-transcript-row="entry"] [data-tool-title]')
              ?.textContent === text,
          finalLabel,
        );
        await page.getByRole("button", { name: "Close with label" }).click();
        await page.waitForFunction(() =>
          document.querySelector(
            '[data-fixture-stage="closed-labeled"][data-fixture-applied-draft="none"]',
          ),
        );
        assert.equal(await row.getAttribute("data-tool-status"), "completed");
        assert.equal(await row.locator("[data-tool-title]").innerText(), finalLabel);
        assert.equal(await row.locator(".tool-row-draft-preview").count(), 0);
      } finally {
        await page.close();
      }
    });
  }

  for (const scenario of ["long", "write"] as const) {
    for (const motion of ["no-preference", "reduce"] as const) {
      await t.test(`${scenario} preview closes visually (${motion})`, async () => {
        const page = await browser.newPage({ reducedMotion: motion });
        try {
          await page.goto(`${url}?${scenario}`);
          await page.getByRole("button", { name: "Chunk 2" }).click();
          const draft = page.locator('[data-streaming-draft="entry"]');
          const preview = draft.locator('.tool-row-draft-preview [data-streaming-field="preview"]');
          const expected = scenario === "write" ? "preview line 1" : "second line";
          await page.waitForFunction(
            (text) =>
              document
                .querySelector('[data-streaming-draft="entry"] .tool-row-draft-preview')
                ?.textContent?.includes(text),
            expected,
          );
          await page.waitForFunction(
            () =>
              !document
                .querySelector('[data-streaming-draft="entry"]')
                ?.getAnimations()
                .some((animation) => animation.playState === "running"),
          );
          const before = (await draft.boundingBox())!.height;
          assert.ok(await preview.isVisible());
          await page.evaluate(() => {
            const animate = Element.prototype.animate;
            Element.prototype.animate = function (keyframes, options) {
              const animation = animate.call(this, keyframes, options);
              if (this.matches('[data-streaming-draft="entry"]')) animation.playbackRate = 0.05;
              return animation;
            };
          });
          await page.getByRole("button", { name: "Finish arguments" }).click();
          await page.waitForFunction(() =>
            document.querySelector(
              '[data-fixture-stage="drafted"][data-fixture-applied-draft="drafted"]',
            ),
          );
          assert.equal(await draft.locator(".tool-row-status").innerText(), "Drafted");
          const outgoing = draft.locator("[data-live-height-outgoing]");
          if (motion === "reduce") {
            assert.equal(await outgoing.count(), 0);
            assert.equal(await preview.count(), 0);
          } else {
            await outgoing.waitFor({ timeout: 1500 });
            assert.equal(await outgoing.getAttribute("aria-hidden"), "true");
            assert.equal(await outgoing.getAttribute("inert"), "");
            assert.match((await outgoing.textContent()) ?? "", new RegExp(expected));
            const geometry = await draft.evaluate((row) => {
              const animation = row.getAnimations().find((item) => item.playState === "running")!;
              const duration = Number(animation.effect!.getTiming().duration);
              animation.currentTime = duration * 0.15;
              const clone = row.querySelector("[data-live-height-outgoing]")!;
              const text = clone.querySelector(".tool-row-draft-preview-content")!;
              const box = row.getBoundingClientRect();
              const natural = row.firstElementChild!.getBoundingClientRect().height;
              const textBox = text.getBoundingClientRect();
              const style = getComputedStyle(text);
              return {
                running: animation.playState,
                height: box.height,
                natural,
                textTop: textBox.top,
                textBottom: textBox.bottom,
                rowTop: box.top,
                rowBottom: box.bottom,
                overflow: getComputedStyle(row).overflow,
                visibility: style.visibility,
                opacity: style.opacity,
              };
            });
            assert.equal(geometry.running, "running");
            assert.ok(
              geometry.height < before && geometry.height > geometry.natural,
              "row is shrinking",
            );
            assert.ok(
              geometry.textTop < geometry.rowBottom && geometry.textBottom > geometry.rowTop,
              "preview intersects the visible row",
            );
            assert.ok(
              geometry.textBottom > geometry.rowBottom,
              "preview is clipped by shrinking row",
            );
            assert.match(geometry.overflow, /clip|hidden/);
            assert.equal(geometry.visibility, "visible");
            assert.notEqual(geometry.opacity, "0");
            await draft.evaluate((row) => row.getAnimations().forEach((item) => item.finish()));
            await outgoing.waitFor({ state: "detached" });
            assert.equal(await preview.count(), 0);
          }
        } finally {
          await page.close();
        }
      });
    }
  }

  for (const stage of ["drafting", "closing"] as const) {
    await t.test(
      `promotion from ${stage} fades the remaining preview into the durable row`,
      async () => {
        const page = await browser.newPage({ reducedMotion: "no-preference" });
        try {
          await page.goto(`${url}?long`);
          await page.getByRole("button", { name: "Chunk 2" }).click();
          const draft = page.locator('[data-streaming-draft="entry"]');
          await draft.getByText("second line", { exact: false }).waitFor();
          await page.waitForFunction(
            () => !document.querySelector('[data-streaming-draft="entry"]')?.getAnimations().length,
          );
          const fullHeight = (await draft.boundingBox())!.height;
          await page.evaluate(() => {
            const animate = Element.prototype.animate;
            Element.prototype.animate = function (keyframes, options) {
              const animation = animate.call(this, keyframes, options);
              if (this.matches("[data-tool-handoff-outgoing], [data-tool-handoff-incoming]"))
                animation.playbackRate = 0.05;
              if (this.matches('[data-streaming-draft="entry"]')) {
                animation.currentTime = Number(animation.effect!.getTiming().duration) * 0.15;
                animation.playbackRate = 0.05;
              }
              return animation;
            };
          });
          if (stage === "closing") {
            await page.getByRole("button", { name: "Finish arguments" }).click();
            await draft.locator("[data-live-height-outgoing]").waitFor();
          }
          await page.getByRole("button", { name: "Promote without label" }).click();
          const outgoing = page.locator("[data-tool-handoff-outgoing]");
          await outgoing.waitFor();
          const panel = outgoing.locator(".tool-row-draft-preview");
          assert.match((await panel.textContent()) ?? "", /second line/);
          assert.equal(
            await page.locator("[data-tool-handoff-incoming] .tool-row-draft-preview").count(),
            0,
          );
          if (stage === "closing") {
            const height = (await outgoing.boundingBox())!.height;
            assert.ok(height < fullHeight, "handoff does not reopen the partially closed preview");
            assert.equal(
              await outgoing.evaluate((node) => getComputedStyle(node).overflow),
              "clip",
            );
          }
          await outgoing.evaluate((node) => node.getAnimations().forEach((item) => item.finish()));
          await outgoing.waitFor({ state: "detached" });
        } finally {
          await page.close();
        }
      },
    );
  }

  await t.test("multiline command stays in a separate panel while drafting", async () => {
    const page = await browser.newPage({ reducedMotion: "reduce" });
    try {
      await page.goto(`${url}?long`);
      await page.getByRole("button", { name: "Chunk 2" }).click();
      const panel = page.locator('[data-streaming-draft="entry"] .tool-row-draft-preview');
      await page.waitForFunction(() =>
        document
          .querySelector('[data-streaming-draft="entry"] .tool-row-draft-preview')
          ?.textContent?.includes("second line"),
      );
      assert.match(await panel.innerText(), /\n.*second line/);
      assert.equal(
        await page.locator('[data-streaming-draft="entry"] [data-tool-title]').innerText(),
        "Terminal",
      );
      const dimensions = await panel.evaluate((node) => ({
        panel: node.getBoundingClientRect(),
        header: node.parentElement!.querySelector(".tool-call-header")!.getBoundingClientRect(),
      }));
      assert.ok(
        dimensions.panel.top >= dimensions.header.bottom - 1 && dimensions.panel.height > 24,
      );
    } finally {
      await page.close();
    }
  });
  for (const action of ["Mismatched request", "Mismatched execution"]) {
    await t.test(action, async () => {
      const page = await browser.newPage({ reducedMotion: "reduce" });
      try {
        await page.goto(url);
        await page.getByRole("button", { name: "Chunk 2" }).click();
        await page.getByRole("button", { name: "Finish arguments" }).click();
        await page.getByRole("button", { name: action }).click();
        await page.waitForFunction(
          (expected) =>
            document.querySelector(
              `[data-fixture-stage="${expected}"][data-fixture-applied-draft="promoted"]`,
            ),
          action === "Mismatched request" ? "wrong-request" : "wrong-execution",
        );
        assert.equal(
          await page.locator('[data-transcript-row="entry"] [data-tool-title]').count(),
          0,
        );
        assert.equal(
          await page.locator('[data-transcript-row="other"] [data-tool-title]').count(),
          0,
        );
        assert.equal(
          await page.locator("[data-transcript-row] .tool-row-draft-preview").count(),
          0,
        );
      } finally {
        await page.close();
      }
    });
  }
});
