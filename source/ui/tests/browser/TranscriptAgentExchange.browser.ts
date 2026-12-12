import assert from "node:assert/strict";
import test from "node:test";
import { chromium } from "playwright";
import { createServer } from "vite";
import { deferred } from "../support/Deferred.ts";
import { afterPaint, recordTranscriptFrames, visibleTranscriptText } from "./TranscriptFrames.ts";

const marker = "This is the line the reader was looking at.";
const prompt = Array.from({ length: 8 }, (_, i) =>
  i === 5 ? marker : `Question line ${i + 1}.`,
).join("\n");
const answer = "The release notes match the changes.";
const askRead = "**/api/sessions/session/tool-calls/request-12/call-12?**";

void test("newer transcript work preserves the old agent exchange being read", async (t) => {
  const server = await createServer({
    configFile: false,
    server: { port: 0, watch: null },
    appType: "custom",
  });
  t.after(() => server.close());
  server.middlewares.use((request, response, next) => {
    if (!request.url?.startsWith("/transcript-agent-exchange")) return next();
    response.setHeader("Content-Type", "text/html");
    response.end(
      '<!doctype html><script type="module" src="/tests/browser/TranscriptAgentExchangeFixture.tsx"></script>',
    );
  });
  await server.listen();
  const browser = await chromium.launch();
  t.after(() => browser.close());
  const url = `${server.resolvedUrls!.local[0]}transcript-agent-exchange`;

  for (const background of [true, false]) {
    await t.test(
      background ? "background ask settles" : "foreground answer stays inline",
      async (t) => {
        const page = await browser.newPage();
        t.after(() => page.close());
        page.setDefaultTimeout(5_000);
        let hold = false;
        const refresh = deferred<void>();
        t.after(() => refresh.resolve());
        await page.route(askRead, async (route) => {
          if (hold) await refresh.promise;
          await route.fulfill({
            json: {
              input: JSON.stringify({ recipient: "Reviewer", prompt, wake: !background }),
              output: background ? "Background tool started" : answer,
              truncated: false,
              projectionFinal: true,
              inputTokens: null,
              outputTokens: null,
            },
          });
        });
        await page.goto(`${url}${background ? "?background" : ""}`);
        const port = page.getByRole("region", { name: "Conversation" });
        const surface = port.locator(".transcript-surface:not(.transcript-stage)");
        await surface
          .locator(".agent-exchange-question")
          .getByText(marker, { exact: false })
          .waitFor();
        if (!background) await surface.getByText(answer, { exact: true }).waitFor();
        await port.evaluate((node) => {
          const question = node.querySelector(".agent-exchange-question")!;
          const bounds = question.getBoundingClientRect();
          node.scrollTop += bounds.top + bounds.height / 2 - node.getBoundingClientRect().top;
        });
        await page.getByRole("button", { name: "Jump to latest" }).waitFor();
        await visibleTranscriptText(page, marker);
        await afterPaint(page);
        const stopRecording = await recordTranscriptFrames(page);
        hold = true;
        await page.getByRole("button", { name: "Publish newer work" }).dispatchEvent("click");
        await port.and(page.locator('[data-transcript-position-version="2"]')).waitFor();
        // Hold the detail read across multiple painted frames of the new surface.
        await afterPaint(page);
        const refreshed = background ? page.waitForResponse(askRead) : null;
        refresh.resolve();
        if (refreshed) assert.equal((await refreshed).ok(), true);
        await afterPaint(page);
        const frames = await stopRecording();
        const nextRow = (frame: (typeof frames)[number]) =>
          frame.rows.find((row) => row.id === "row-13");
        const initial = nextRow(frames[0]!);
        assert.ok(initial && initial.top > 0, "the row beneath the exchange must be on screen");
        const published = frames.filter(({ positionVersion }) => positionVersion === "2");
        assert.ok(
          published.length > 1,
          "sample the new surface before and after releasing the read",
        );
        for (const frame of published) {
          const exchange = frame.rows.find((row) => row.id === "row-12");
          assert.ok(
            exchange && exchange.text.includes(marker),
            `the visible question disappeared; the viewport now starts at ${frame.rows[0]?.id}`,
          );
          if (!background)
            assert.ok(exchange.text.includes(answer), "the inline answer disappeared");
          const next = nextRow(frame);
          assert.ok(
            next && Math.abs(next.top - initial.top) <= 1,
            `row beneath the exchange shifted from ${initial.top} to ${next?.top ?? "offscreen"}`,
          );
        }
        await visibleTranscriptText(page, marker);
        assert.equal(
          await surface.getByText("Answer", { exact: true }).count(),
          background ? 0 : 1,
        );
      },
    );
  }
});
