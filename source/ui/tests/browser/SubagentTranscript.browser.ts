import assert from "node:assert/strict";
import test from "node:test";
import { chromium, type Page } from "playwright";
import type { TranscriptWatch } from "../../sessions/transcript/TranscriptProtocol.ts";
import { startTranscriptHost, waitForRun } from "./TranscriptHost.ts";

// Run explicitly with a Release Server containing the built production UI.
const options = { skip: process.env.URD_PROJECTED_BROWSER_TESTS !== "1", timeout: 120_000 };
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
  "completed subagent inspection uses the root's projected transcript watch",
  options,
  async (t) => {
    const host = await startTranscriptHost(t);
    const root = await host.create();
    const callId = "inspect-child";
    const childMarker = "Child inspection fixture report marker.";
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
      { text: childMarker },
      (request) => request.tools?.some((tool) => tool.function?.name === "write") === true,
    );
    await waitForRun(host.client, root, await host.run(root, "Delegate a child report"));
    const signal = AbortSignal.timeout(10_000);
    const history = await host.client.getHistory(
      root,
      { mode: "latest", expectedHistoryRevision: 0 },
      signal,
    );
    const tool = history.entries.find((entry) => entry.tool?.callId === callId)?.tool;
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
        reducedMotion: "reduce",
      }),
      root,
      async (page) => {
        page.on("request", (request) => {
          const path = new URL(request.url()).pathname;
          if (path.includes("/markdown/") || path.includes("/support/")) legacyReads.push(path);
        });
      },
    );
    const rootPane = page.locator("#chat-view");
    const rootTranscript = rootPane.locator("[data-projected-transcript]");
    await rootTranscript.getByText(rootMarker, { exact: true }).waitFor({ state: "visible" });
    const openChild = () =>
      page.locator(
        `#chat-view [data-subagent-row][data-tool-call-id="${callId}"] button.subagent-title`,
      );
    await openChild().waitFor({ state: "visible" });
    const [watch] = await Promise.all([waitForChildWatch(page, child.id), openChild().click()]);
    assert.equal(watch.version, 4);
    assert.equal(watch.root, root, "child watch must use its registered root");

    const breadcrumb = page.getByRole("navigation", { name: "Conversation path" });
    await breadcrumb.locator('[aria-current="page"]').waitFor({ state: "visible" });
    const childTranscript = page.locator("#chat-view [data-projected-transcript]");
    await childTranscript.getByText(childMarker, { exact: true }).waitFor({ state: "visible" });
    assert.equal(
      await childTranscript
        .locator("[data-projected-row]")
        .filter({ hasText: childMarker })
        .count(),
      1,
    );

    await breadcrumb.getByRole("button").first().click();
    await rootTranscript.getByText(rootMarker, { exact: true }).waitFor({ state: "visible" });
    await openChild().click();
    await childTranscript.getByText(childMarker, { exact: true }).waitFor({ state: "visible" });
    assert.equal(
      await childTranscript
        .locator("[data-projected-row]")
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
