import assert from "node:assert/strict";
import { randomUUID } from "node:crypto";
import test from "node:test";
import { afterPaint } from "../../support/AfterPaint.ts";
import { chromiumFixture } from "../../support/ChromiumFixture.ts";
import { deferred } from "../../support/Deferred.ts";
import { transcriptHostFixture, waitForRun } from "../transcript/TranscriptHost.ts";

const chromium = chromiumFixture();
const getHost = transcriptHostFixture();

for (const receipt of ["before history", "after reply", "after recovery"]) {
  void test(`saved image handoff with edit receipt ${receipt}`, async (t) => {
    const host = await getHost();
    const id = await host.create();
    host.model.enqueue({ text: "Old reply" });
    const original = await host.client.submitMessage(id, {
      submissionId: randomUUID(),
      expectedHistoryRevision: 0,
      text: "Before edit",
      llmSelection: { ...host.llmSelection, supportsImages: true },
    });
    assert.ok(original.executionId);
    await waitForRun(host.client, id, original.executionId);
    const page = await host.browserPage(await chromium.newContext(t), id);
    await page.locator("[data-transcript] .message-user").click();
    const draft = page.getByRole("textbox", { name: "Edit message" });
    await draft.fill("New prompt");
    await draft.evaluate(async (input) => {
      const canvas = document.createElement("canvas");
      canvas.width = 96;
      canvas.height = 64;
      const paint = canvas.getContext("2d")!;
      const clipboardData = new DataTransfer();
      for (const color of ["#ff0000", "#13579b"]) {
        paint.fillStyle = color;
        paint.fillRect(0, 0, 96, 64);
        const blob = await new Promise<Blob>((resolve) => canvas.toBlob((blob) => resolve(blob!)));
        clipboardData.items.add(new File([blob], `${color}.png`, { type: blob.type }));
      }
      input.dispatchEvent(new ClipboardEvent("paste", { clipboardData, bubbles: true }));
    });
    const editor = page.locator(".message-editor");
    await editor.getByAltText("Attached image").nth(1).waitFor();
    await editor.getByRole("button", { name: "Remove image 1" }).click();
    const acknowledgement = deferred<void>();
    const history = deferred<void>();
    const image = deferred<void>();
    await page.route("**/message-edits", async (route) => {
      const response = await route.fetch();
      await acknowledgement.promise;
      if (receipt === "after recovery") await route.fulfill({ status: 503 });
      else await route.fulfill({ response });
    });
    await page.route("**/api/events/*/transcript", async (route) => {
      await history.promise;
      await route.continue();
    });
    await page.route("**/user-images/*", async (route) => {
      await image.promise;
      await route.continue();
    });
    const reply = host.model.enqueueHeld({ text: "New reply" });
    const reset = page.waitForRequest("**/api/events/*/transcript");
    const save = page.waitForRequest("**/message-edits");
    const bubble = page.locator(".message-user:visible").filter({ hasText: "New prompt" });
    const preview = page.locator(".message-user canvas:visible");
    const sending = page.getByText("Sending edit…");
    async function checkPreview() {
      await afterPaint(page);
      const [pixels, inPrompt, oldReplies, prompts] = await Promise.all([
        preview.evaluateAll((nodes) =>
          nodes.map((node) =>
            Array.from((node as HTMLCanvasElement).getContext("2d")!.getImageData(0, 0, 1, 1).data),
          ),
        ),
        bubble.locator("canvas").count(),
        page.getByText("Old reply").count(),
        page.getByText("New prompt").filter({ visible: true }).count(),
      ]);
      assert.deepEqual(pixels, [[19, 87, 155, 255]], "only the submitted image should be visible");
      assert.equal(inPrompt, 1, "keep the image inside its prompt");
      assert.equal(oldReplies, 0);
      assert.equal(prompts, 1);
    }
    try {
      await page.getByRole("button", { name: "Send edited message" }).click();
      const { operationId } = (await save).postDataJSON() as { operationId: string };
      await reset;
      await draft.waitFor({ state: "detached" });
      await sending.waitFor();
      await checkPreview();
      if (receipt !== "after reply") {
        acknowledgement.resolve();
        await sending.waitFor({ state: "hidden" });
        if (receipt === "after recovery") {
          const check = page.getByRole("button", { name: "Check receipt" });
          await check.waitFor();
          assert.equal(await preview.count(), 0, "an uncertain edit is not an accepted prompt");
          await check.click();
          await check.waitFor({ state: "hidden" });
        }
        await checkPreview();
      }
      const loading = page.waitForRequest("**/user-images/*");
      history.resolve();
      await loading;
      await page.locator(`[data-transcript-row="${operationId}"] .transcript-image`).waitFor();
      await checkPreview();
      reply.release();
      await page.getByText("New reply").waitFor();
      await checkPreview();
      if (receipt === "after reply") {
        acknowledgement.resolve();
        await sending.waitFor({ state: "hidden" });
        await checkPreview();
      }
    } finally {
      reply.release();
      acknowledgement.resolve();
      history.resolve();
      image.resolve();
    }
    await bubble.getByAltText("Attached image").waitFor();
    assert.equal(await preview.count(), 0);
  });
}
