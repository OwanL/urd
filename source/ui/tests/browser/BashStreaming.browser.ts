import assert from "node:assert/strict";
import { mkdtemp, rm } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";
import { chromium, type Page } from "playwright";
import { createServer } from "vite";

const command = "printf abcdefghijklmnopqrstuvwxyz";
const finalLabel = "printf abcdefg…";

void test("Bash streaming keeps the actual preview through drafting and promotion", async (t) => {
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

  for (const length of ["short", "long"] as const) {
    await t.test(
      `${length} command stays on the icon line through the label crossfade`,
      async () => {
        const page = await browser.newPage({ reducedMotion: "no-preference" });
        try {
          await page.addInitScript(() => {
            const original = window.setTimeout.bind(window);
            window.setTimeout = ((handler: TimerHandler, delay?: number, ...args: unknown[]) =>
              original(handler, delay === 160 ? 1200 : delay, ...args)) as typeof window.setTimeout;
          });
          await page.goto(`${url}${length === "long" ? "?long" : ""}`);
          await page.addStyleTag({
            content:
              '[data-bash-preview-fading="true"] .tool-row-bash-preview, [data-bash-preview-fading="true"] .tool-row-title { animation-duration: 1s !important; }',
          });
          const fixture = page.locator("[data-fixture-stage]");
          const row = page.locator(
            '[data-transcript-row="entry"] [data-tool-call-id="call"], [data-streaming-draft="entry"] [data-tool-row-kind="draft"]',
          );
          const assertInline = async (stage: string) => {
            const geometry = await row.evaluate((element) => {
              const icon = element.querySelector("[data-tool-icon]")!.getBoundingClientRect();
              const preview = element
                .querySelector(".tool-row-bash-preview")!
                .getBoundingClientRect();
              const bounds = element.getBoundingClientRect();
              return {
                icon: { x: icon.x, y: icon.y, height: icon.height, right: icon.right },
                preview: {
                  x: preview.x,
                  y: preview.y,
                  height: preview.height,
                  right: preview.right,
                },
                row: { height: bounds.height, right: bounds.right },
              };
            });
            assert.ok(
              geometry.preview.x >= geometry.icon.right,
              `${stage}: preview follows icon: ${JSON.stringify(geometry)}`,
            );
            assert.ok(
              Math.abs(
                geometry.preview.y +
                  geometry.preview.height / 2 -
                  (geometry.icon.y + geometry.icon.height / 2),
              ) <= 2,
              `${stage}: preview and icon share a line: ${JSON.stringify(geometry)}`,
            );
            assert.ok(
              geometry.preview.height <= 24 && geometry.row.height <= 32,
              `${stage}: command remains single-line: ${JSON.stringify(geometry)}`,
            );
            assert.ok(
              geometry.preview.right <= geometry.row.right + 1,
              `${stage}: preview is contained: ${JSON.stringify(geometry)}`,
            );
          };
          await preview(page, "printf abcdefgh");
          await assertInline("first chunk");
          await page.getByRole("button", { name: "Chunk 2" }).click();
          await fixture.locator('[data-streaming-field="preview"]').waitFor();
          await page.waitForFunction((long) => {
            const text = document.querySelector('[data-streaming-field="preview"]')?.textContent;
            return long
              ? text?.includes("second line")
              : text === "printf abcdefghijklmnopqrstuvwxyz";
          }, length === "long");
          await assertInline("full command");
          await page.getByRole("button", { name: "Finish arguments" }).click();
          await fixture.waitFor();
          await page.waitForFunction(() =>
            document.querySelector(
              '[data-fixture-stage="drafted"][data-fixture-applied-draft="drafted"]',
            ),
          );
          await assertInline("drafted");
          await page.getByRole("button", { name: "Promote without label" }).click();
          await page.waitForFunction(() =>
            document.querySelector(
              '[data-fixture-stage="unlabeled"][data-fixture-applied-draft="promoted"] [data-tool-row-kind="call"]',
            ),
          );
          await assertInline("promoted without label");
          await page.getByRole("button", { name: "Supply final label" }).click();
          await page.waitForFunction(() =>
            document.querySelector(
              '[data-fixture-stage="labeled"][data-fixture-applied-label="true"] [data-bash-preview-fading="true"]',
            ),
          );
          await assertInline("crossfade");
          const overlap = await row.evaluate((element) => {
            const preview = element
              .querySelector(".tool-row-bash-preview")!
              .getBoundingClientRect();
            const title = element.querySelector("[data-tool-title]")!.getBoundingClientRect();
            return {
              x: Math.min(preview.right, title.right) - Math.max(preview.left, title.left),
              y: Math.min(preview.bottom, title.bottom) - Math.max(preview.top, title.top),
            };
          });
          assert.ok(
            overlap.x > 0 && overlap.y > 0,
            `preview and title overlap during crossfade: ${JSON.stringify(overlap)}`,
          );
          await page.waitForFunction(
            () =>
              !document.querySelector(
                '[data-transcript-row="entry"] [data-streaming-field="preview"]',
              ),
          );
          const finalGeometry = await row.evaluate((element) => {
            const icon = element.querySelector("[data-tool-icon]")!.getBoundingClientRect();
            const title = element.querySelector("[data-tool-title]")!.getBoundingClientRect();
            return {
              iconY: icon.y + icon.height / 2,
              titleY: title.y + title.height / 2,
              height: element.getBoundingClientRect().height,
            };
          });
          assert.ok(
            Math.abs(finalGeometry.iconY - finalGeometry.titleY) <= 2 && finalGeometry.height <= 32,
            `final title stays inline: ${JSON.stringify(finalGeometry)}`,
          );
        } finally {
          await page.close();
        }
      },
    );
  }

  for (const scenario of ["no-preference", "reduce", "promotion-gap"] as const) {
    await t.test(scenario, async () => {
      const page = await browser.newPage({
        reducedMotion: scenario === "reduce" ? "reduce" : "no-preference",
      });
      try {
        if (scenario === "no-preference") {
          // Keep the production cleanup in step with slowed CSS for observable intermediate frames.
          await page.addInitScript(() => {
            const original = window.setTimeout.bind(window);
            window.setTimeout = ((handler: TimerHandler, delay?: number, ...args: unknown[]) =>
              original(handler, delay === 160 ? 1200 : delay, ...args)) as typeof window.setTimeout;
          });
        }
        await page.goto(url);
        if (scenario === "no-preference")
          await page.addStyleTag({
            content:
              '[data-bash-preview-fading="true"] .tool-row-bash-preview, [data-bash-preview-fading="true"] .tool-row-title { animation-duration: 1s !important; }',
          });
        await preview(page, "printf abcdefgh");
        await page.getByRole("button", { name: "Chunk 2" }).click();
        await preview(page, command);
        await page.getByRole("button", { name: "Finish arguments" }).click();
        await page.waitForFunction(() =>
          document.querySelector('[data-tool-row-kind="draft"]')?.textContent?.includes("Drafted"),
        );
        if (scenario !== "promotion-gap") await preview(page, command);
        await page.evaluate(() => {
          const observer = new MutationObserver(() => {
            if (
              document.querySelector(
                '[data-bash-preview-fading="true"], [data-tool-handoff-outgoing], [data-tool-handoff-incoming]',
              )
            )
              document.documentElement.dataset.promotionFadeSeen = "true";
          });
          observer.observe(document.body, { subtree: true, childList: true, attributes: true });
          (
            document.body as HTMLElement & { promotionObserver?: MutationObserver }
          ).promotionObserver = observer;
        });
        await page.getByRole("button", { name: "Promote without label" }).click();
        await page
          .locator(
            '[data-transcript-row="entry"] [data-tool-row-kind="call"][data-tool-call-id="call"]',
          )
          .waitFor();
        await preview(page, command);
        assert.equal(
          await page
            .locator(
              '[data-bash-preview-fading="true"], [data-tool-handoff-outgoing], [data-tool-handoff-incoming]',
            )
            .count(),
          0,
          "promotion itself must not fade",
        );
        assert.equal(
          await page.evaluate(() => {
            (
              document.body as HTMLElement & { promotionObserver?: MutationObserver }
            ).promotionObserver?.disconnect();
            return document.documentElement.dataset.promotionFadeSeen;
          }),
          undefined,
          "promotion did not transiently fade",
        );
        await page
          .locator('[data-transcript-row="entry"] [data-tool-call-id="call"]')
          .evaluate((row) => row.setAttribute("data-fixture-identity", "original"));
        assert.equal(
          await page
            .locator(
              '[data-transcript-row="entry"] [data-tool-row-kind="call"][data-tool-call-id="call"]',
            )
            .count(),
          1,
        );
        assert.equal(
          await page.locator('[data-streaming-draft="entry"]').count(),
          0,
          "promotion removes the draft row",
        );
        assert.equal(
          await page
            .locator('[data-transcript-row="other"] [data-streaming-field="preview"]')
            .count(),
          0,
          "preview does not leak to another call",
        );
        assert.equal(
          await page.locator('[data-transcript-row="other"] [data-tool-title]').count(),
          0,
          "same call ID in another execution and request does not inherit the draft title",
        );
        await page.getByRole("button", { name: "Supply final label" }).click();
        await page
          .locator('[data-transcript-row="entry"] [data-tool-call-id="call"] [data-tool-title]')
          .filter({ hasText: finalLabel })
          .waitFor();
        assert.equal(
          await page
            .locator('[data-transcript-row="entry"] [data-tool-call-id="call"]')
            .getAttribute("data-fixture-identity"),
          "original",
          "label updates the existing row",
        );
        if (scenario === "no-preference") {
          const fading = page.locator(
            '[data-transcript-row="entry"] [data-tool-call-id="call"][data-bash-preview-fading="true"]',
          );
          await fading.waitFor({ timeout: 2000 });
          await page.waitForTimeout(120);
          const opacity = await fading.evaluate((row) => ({
            preview: Number(getComputedStyle(row.querySelector(".tool-row-bash-preview")!).opacity),
            label: Number(getComputedStyle(row.querySelector(".tool-row-title")!).opacity),
          }));
          assert.ok(
            opacity.preview > 0 && opacity.preview < 1,
            `preview fades out: ${opacity.preview}`,
          );
          assert.ok(opacity.label > 0 && opacity.label < 1, `label fades in: ${opacity.label}`);
        } else if (scenario === "reduce") {
          assert.equal(
            await page
              .locator(
                '[data-bash-preview-fading="true"], [data-tool-handoff-outgoing], [data-tool-handoff-incoming]',
              )
              .count(),
            0,
            "reduced motion skips fade",
          );
        }
        await page.waitForFunction(
          () =>
            !document.querySelector(
              '[data-transcript-row="entry"] [data-streaming-field="preview"]',
            ),
        );
        assert.equal(
          await page
            .locator(
              '[data-bash-preview-fading="true"], [data-tool-handoff-outgoing], [data-tool-handoff-incoming]',
            )
            .count(),
          0,
          "fade artifacts are cleaned up",
        );
      } finally {
        await page.close();
      }
    });
  }
  await t.test(
    "closed final frame retains the visible preview for the label crossfade",
    async () => {
      const page = await browser.newPage({ reducedMotion: "no-preference" });
      try {
        await page.addInitScript(() => {
          const original = window.setTimeout.bind(window);
          window.setTimeout = ((handler: TimerHandler, delay?: number, ...args: unknown[]) =>
            original(handler, delay === 160 ? 1200 : delay, ...args)) as typeof window.setTimeout;
        });
        await page.goto(url);
        await preview(page, "printf abcdefgh");
        await page.getByRole("button", { name: "Chunk 2" }).click();
        await preview(page, command);
        await page.getByRole("button", { name: "Finish arguments" }).click();
        await page.getByRole("button", { name: "Promote without label" }).click();
        const row = page.locator('[data-transcript-row="entry"] [data-tool-call-id="call"]');
        await row.waitFor();
        await row.locator('[data-streaming-field="preview"]').waitFor();
        await preview(page, command);
        await page.getByRole("button", { name: "Close with label" }).click();
        await row.locator("[data-tool-title]").filter({ hasText: finalLabel }).waitFor();
        const retainedPreview = row.locator('[data-streaming-field="preview"]');
        assert.equal(
          await retainedPreview.count(),
          1,
          await row.evaluate((element) => element.outerHTML),
        );
        assert.equal(await row.getAttribute("data-bash-preview-fading"), "true");
        assert.equal(await row.locator('[data-streaming-field="preview"]').innerText(), command);
      } finally {
        await page.close();
      }
    },
  );
  for (const action of [
    "Discard draft",
    "Close tool",
    "Mismatched request",
    "Mismatched execution",
  ]) {
    await t.test(action, async () => {
      const page = await browser.newPage({ reducedMotion: "reduce" });
      try {
        await page.goto(url);
        await page.getByRole("button", { name: "Chunk 2" }).click();
        await page.getByRole("button", { name: "Finish arguments" }).click();
        await page.getByRole("button", { name: "Promote without label" }).click();
        await preview(page, command);
        await page.getByRole("button", { name: action }).click();
        await page.waitForFunction(
          () =>
            !document.querySelector(
              '[data-transcript-row="entry"] [data-streaming-field="preview"]',
            ),
        );
        assert.equal(
          await page
            .locator('[data-transcript-row="entry"] [data-bash-preview-fading="true"]')
            .count(),
          0,
        );
      } finally {
        await page.close();
      }
    });
  }
});

async function preview(page: Page, text: string) {
  const preview = page.locator('[data-streaming-field="preview"]');
  await page.waitForFunction(
    () => document.querySelectorAll('[data-streaming-field="preview"]').length === 1,
    undefined,
    { timeout: 2000 },
  );
  await preview.waitFor({ timeout: 2000 });
  await page.waitForFunction(
    (expected) =>
      document.querySelector('[data-streaming-field="preview"]')?.textContent === expected,
    text,
  );
  assert.equal(await preview.count(), 1, "there is exactly one live preview");
  assert.equal(await preview.innerText(), text);
}
