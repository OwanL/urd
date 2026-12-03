import assert from "node:assert/strict";
import test from "node:test";
import { chromium } from "playwright";
import { startTranscriptHost, waitForRun } from "./TranscriptHost.ts";

// Requires the Release server and production UI bundle; no external provider is used.
const options = { skip: process.env.URD_PROJECTED_BROWSER_TESTS !== "1", timeout: 120_000 };

void test(
  "simple transcript preserves mounted selection, Markdown and link privacy",
  options,
  async (t) => {
    const host = await startTranscriptHost(t);
    const id = await host.create();
    const answer = [
      "Selectable synthetic answer with **bold words** and a final marker.",
      "[Safe destination](https://example.com/private) and [Unsafe destination](javascript:alert(1))",
      "```ts\nconst first = 1;\nconst last = 2;\n```",
      "| Name | Value |\n| --- | ---: |\n| Alpha | 42 |\n| Omega | 99 |",
    ].join("\n\n");
    await waitForRun(
      host.client,
      id,
      await host.run(id, "Synthetic markdown request", { text: answer }),
    );
    const browser = await chromium.launch();
    t.after(() => browser.close());
    const context = await browser.newContext({
      permissions: ["clipboard-read", "clipboard-write"],
    });
    const external: string[] = [];
    const page = await host.browserPage(context, id, async (page) => {
      page.on("request", (request) => {
        if (new URL(request.url()).origin !== host.origin.origin) external.push(request.url());
      });
    });
    const conversation = page.getByRole("region", { name: "Conversation" });
    const paragraph = conversation.locator("p").filter({ hasText: "Selectable synthetic answer" });
    await paragraph.waitFor();
    const selected = await paragraph.evaluate((element) => {
      const range = document.createRange();
      range.selectNodeContents(element);
      const selection = window.getSelection()!;
      selection.removeAllRanges();
      selection.addRange(range);
      return selection.toString();
    });
    assert.equal(selected, "Selectable synthetic answer with bold words and a final marker.");
    await page.keyboard.press("Control+c");
    assert.equal(await page.evaluate(() => navigator.clipboard.readText()), selected);
    assert.equal(await page.getByRole("textbox", { name: "Edit message" }).count(), 0);
    const safe = conversation.getByRole("link", { name: "Safe destination" });
    assert.equal(await safe.getAttribute("href"), "https://example.com/private");
    assert.equal(await conversation.getByRole("link", { name: "Unsafe destination" }).count(), 0);
    assert.equal(await conversation.getByText("Unsafe destination").count(), 1);
    const code = conversation.locator('pre[aria-label="Code"]');
    assert.match(await code.innerText(), /const first = 1;\s*const last = 2;/u);
    const table = conversation.getByRole("table");
    assert.deepEqual(await table.locator("tr").allTextContents(), [
      "NameValue",
      "Alpha42",
      "Omega99",
    ]);
    assert.deepEqual(external, [], "rendering links must not contact external destinations");
  },
);

void test(
  "simple transcript continuation supports cancel and retrying an edit",
  options,
  async (t) => {
    const host = await startTranscriptHost(t);
    const id = await host.create();
    const prompt =
      Array.from(
        { length: 100 },
        (_, i) => `Prompt paragraph ${i}: ${"synthetic content ".repeat(12)}`,
      ).join("\n\n") + "\n\nContinuation edit marker";
    await waitForRun(host.client, id, await host.run(id, prompt, { text: "Original answer" }));
    const browser = await chromium.launch();
    t.after(() => browser.close());
    const page = await host.browserPage(
      await browser.newContext({ viewport: { width: 900, height: 600 } }),
      id,
    );
    const marker = page.getByText("Continuation edit marker", { exact: true });
    await marker.waitFor();
    const block = marker.locator("xpath=ancestor::*[@data-projected-block][1]");
    await marker.hover();
    await block.getByRole("button", { name: "Edit message" }).click();
    const editor = page.getByRole("textbox", { name: "Edit message" });
    await editor.waitFor();
    await page.waitForFunction(
      (text) =>
        (
          document.querySelector(
            'textarea[aria-label="Edit message"]',
          ) as HTMLTextAreaElement | null
        )?.value === text,
      prompt,
    );
    await editor.fill("Discarded edit");
    await page.getByRole("button", { name: "Cancel", exact: true }).click();
    await marker.waitFor();
    await marker.hover();
    await block.getByRole("button", { name: "Edit message" }).click();
    await page.waitForFunction(
      (text) =>
        (
          document.querySelector(
            'textarea[aria-label="Edit message"]',
          ) as HTMLTextAreaElement | null
        )?.value === text,
      prompt,
    );
    await editor.fill("Saved synthetic edit");
    let attempts = 0;
    const submissions: string[] = [];
    await page.route(`**/api/sessions/${id}/message-edits`, async (route) => {
      submissions.push(route.request().postData()!);
      if (++attempts === 1) await route.abort("failed");
      else await route.continue();
    });
    host.model.enqueue({ text: "Edited answer" });
    await page.getByRole("button", { name: "Save", exact: true }).click();
    await page.getByRole("button", { name: "Retry save" }).click();
    await page.getByText("Saved synthetic edit", { exact: true }).waitFor();
    await page.getByText("Edited answer", { exact: true }).waitFor();
    assert.equal(attempts, 2);
    assert.equal(
      submissions[0],
      submissions[1],
      "retry must reuse the original journaled submission",
    );
  },
);
