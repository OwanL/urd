import assert from "node:assert/strict";
import test from "node:test";
import { chromium, type Page } from "playwright";
import type { TranscriptWatch } from "../../sessions/transcript/TranscriptProtocol.ts";
import { readTranscript } from "../support/ReadTranscript.ts";
import { startTranscriptHost, waitForRun } from "./TranscriptHost.ts";

// Run explicitly with a Release Server containing the built production UI.
const options = { timeout: 120_000 };
const watchPath = /\/api\/events\/[^/]+\/transcript$/;

async function waitForChildWatch(page: Page, session: string) {
  const request = await page.waitForRequest((request) => {
    if (request.method() !== "POST" || !watchPath.test(new URL(request.url()).pathname))
      return false;
    const body = request.postDataJSON() as Partial<TranscriptWatch> | null;
    return body?.session === session && body.target?.kind === "tail";
  });
  return request.postDataJSON() as TranscriptWatch;
}

void test(
  "completed subagent inspection uses the root tab's authorized transcript watch",
  options,
  async (t) => {
    const host = await startTranscriptHost(t);
    const root = await host.create();
    const callId = "inspect-child";
    const childMarker = "Child inspection fixture report marker.";
    const secondLine = "This line is available in the call inspector.";
    const rootMarker = "Root delegation fixture completed.";
    host.model.enqueue({
      text: "",
      toolCall: {
        id: callId,
        name: "subagent",
        arguments: {
          bucket: "small",
          includeUserInput: false,
          task: "Produce the fixture report.",
        },
      },
    });
    host.model.enqueue({ text: rootMarker });
    host.child.enqueue(
      { text: `${childMarker}\n\n${secondLine}` },
      (request) => request.tools?.some((tool) => tool.function?.name === "write") === true,
    );
    await waitForRun(host.client, root, await host.run(root, "Delegate a child report"));
    const signal = AbortSignal.timeout(10_000);
    const window = await readTranscript(host.origin, root, signal);
    const tool = window.rows.find((row) => row.entry.tool?.callId === callId)?.entry.tool;
    assert.ok(tool, "fixture must contain the delegation tool call");
    const child = await host.client.getSubagentForCall(root, tool.requestId, callId, signal);
    assert.ok(child, "fixture must have a registered child");
    assert.equal(child.parentId, root);

    const browser = await chromium.launch();
    t.after(() => browser.close());
    const legacyReads: string[] = [];
    const page = await host.browserPage(
      await browser.newContext({
        viewport: { width: 1_280, height: 800 },
      }),
      root,
      async (page) => {
        await page.addInitScript(() => {
          document.addEventListener("DOMContentLoaded", () => {
            const style = document.createElement("style");
            style.textContent =
              ".transcript-tab-enter { animation-play-state: paused !important; }";
            document.head.append(style);
          });
        });
        page.on("request", (request) => {
          const path = new URL(request.url()).pathname;
          if (path.includes("/markdown/") || path.includes("/support/")) legacyReads.push(path);
        });
      },
    );
    const rootPane = page.locator("#chat-view");
    const rootTranscript = rootPane.locator("[data-transcript]");
    await rootTranscript.getByText(rootMarker, { exact: true }).waitFor({ state: "visible" });
    assert.equal(
      await page.locator(".transcript-tab-enter").count(),
      0,
      "first reveal does not fade",
    );
    await rootTranscript.locator('[data-work-trigger][aria-expanded="false"]').click();
    const openChild = () =>
      page.locator(
        `#chat-view [data-subagent-row][data-tool-call-id="${callId}"] button.subagent-title`,
      );
    await openChild().waitFor({ state: "visible" });
    const row = rootTranscript.locator(`[data-subagent-row][data-tool-call-id="${callId}"]`);
    assert.equal(
      await row.locator(".subagent-surface").getAttribute("data-subagent-state"),
      "completed",
    );
    const preview = row.locator(".subagent-preview");
    await preview.getByText(childMarker, { exact: false }).waitFor({ state: "visible" });
    assert.ok((await preview.boundingBox())!.height <= 30, "the inline report fits one line");
    assert.equal(await preview.getAttribute("aria-expanded"), null);

    await openChild().hover();
    const inspection = page.getByRole("dialog", { name: "Tool call details" });
    await page.waitForTimeout(100);
    assert.equal(
      await inspection.count(),
      0,
      "hovering the subagent title does not open inspection",
    );
    await row.getByRole("button", { name: "Inspect subagent call" }).hover();
    await inspection.getByText(secondLine, { exact: false }).waitFor({ state: "visible" });
    const raw = inspection.getByRole("button", { name: "Raw", exact: true });
    if ((await raw.getAttribute("aria-expanded")) === "false") await raw.click();
    await inspection
      .locator(".tool-inspection-raw")
      .getByText("Produce the fixture report.", { exact: false })
      .waitFor();
    await page.keyboard.press("Escape");
    await inspection.waitFor({ state: "hidden" });

    const [watch] = await Promise.all([waitForChildWatch(page, child.id), openChild().click()]);
    assert.equal(watch.version, 4);
    assert.equal(watch.root, root, "child watch must use its registered root");

    const breadcrumb = page.getByRole("navigation", { name: "Conversation path" });
    await breadcrumb.locator('[aria-current="page"]').waitFor({ state: "visible" });
    const childTranscript = page.locator("#chat-view [data-transcript]");
    await childTranscript.getByText(childMarker, { exact: true }).waitFor({ state: "visible" });
    assert.equal(
      await page.locator("#chat-view .transcript-viewport.transcript-tab-enter").count(),
      1,
    );
    assert.equal(
      await childTranscript
        .locator("[data-transcript-row]")
        .filter({ hasText: childMarker })
        .count(),
      1,
    );

    await breadcrumb.getByRole("button").first().click();
    await rootTranscript.getByText(rootMarker, { exact: true }).waitFor({ state: "visible" });
    assert.equal(
      await page.locator(".transcript-tab-enter").count(),
      1,
      "return cancels the child fade",
    );
    assert.equal(
      await page.locator("#chat-view .transcript-viewport.transcript-tab-enter").count(),
      1,
    );
    await page.waitForFunction(() => {
      const chat = document.querySelector("#chat-view");
      return chat?.contains(document.activeElement) && document.activeElement !== document.body;
    });
    await page.emulateMedia({ reducedMotion: "reduce" });
    await openChild().click();
    await childTranscript.getByText(childMarker, { exact: true }).waitFor({ state: "visible" });
    assert.equal(await page.locator(".transcript-tab-enter").count(), 0);
    assert.equal(
      await childTranscript
        .locator("[data-transcript-row]")
        .filter({ hasText: childMarker })
        .count(),
      1,
    );
    assert.deepEqual(
      legacyReads,
      [],
      "inspection and return must not fetch legacy Markdown or support data",
    );
  },
);
