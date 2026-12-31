import assert from "node:assert/strict";
import test from "node:test";
import { afterPaint } from "../../support/AfterPaint.ts";
import { deferred } from "../../support/Deferred.ts";
import { selection } from "../../support/fixtures/SessionSnapshots.ts";
import { chatId, startMembershipHost } from "../../workspace/WorkspaceMembershipHost.ts";

void test("an image-only message moves from the draft into the transcript before acceptance", async (t) => {
  const id = chatId(1);
  const host = await startMembershipHost(t, [id], { ...selection, supportsImages: true });
  const { page, url } = await host.view(id);
  const acknowledge = deferred<void>();
  t.after(() => acknowledge.resolve());
  let image: Buffer;
  await page.route(`**/api/sessions/${id}/user-images/*`, (route) => {
    if (route.request().method() === "GET")
      return route.fulfill({ contentType: "image/png", body: image });
    image = route.request().postDataBuffer()!;
    const imageId = route.request().url().split("/").at(-1);
    return route.fulfill({ json: { imageId, width: 80, height: 80 } });
  });
  await page.route(`**/api/sessions/${id}/prompt-queue`, async (route) => {
    if (route.request().method() !== "POST") return route.fallback();
    await acknowledge.promise;
    await route.fulfill({ status: 400 });
  });
  await page.goto(url);
  await page.getByRole("textbox", { name: "Message" }).evaluate(async (input) => {
    const canvas = document.createElement("canvas");
    canvas.width = canvas.height = 80;
    const blob = await new Promise<Blob>((resolve) => canvas.toBlob((blob) => resolve(blob!)));
    const clipboardData = new DataTransfer();
    clipboardData.items.add(new File([blob], "image.png", { type: blob.type }));
    input.dispatchEvent(
      new ClipboardEvent("paste", { clipboardData, bubbles: true, cancelable: true }),
    );
  });
  const draft = page.locator(".draft-image-card");
  await draft.getByAltText("Attached image").waitFor();
  await page.getByRole("button", { name: "Send", exact: true }).click();
  await afterPaint(page);
  const preview = page.locator(".message-user .stored-user-image");
  assert.equal(await draft.count(), 0);
  assert.equal(await preview.count(), 1);
  await preview.getByAltText("Attached image").waitFor();
  acknowledge.resolve();
  await draft.getByAltText("Attached image").waitFor();
  assert.equal(await preview.count(), 0);
});

void test("a pasted preview stays visible and stationary until its stored image is ready", async (t) => {
  const id = chatId(1);
  const host = await startMembershipHost(t, [id], { ...selection, supportsImages: true });
  const { page, url } = await host.view(id);
  const uploaded = deferred<void>();
  const reading = deferred<void>();
  const stored = deferred<void>();
  t.after(() => {
    uploaded.resolve();
    stored.resolve();
  });
  const svg =
    '<svg xmlns="http://www.w3.org/2000/svg" width="24" height="24"><circle cx="12" cy="12" r="10"/></svg>';
  await page.route(`**/api/sessions/${id}/user-images/*`, async (route) => {
    if (route.request().method() === "PUT") {
      await uploaded.promise;
      const imageId = route.request().url().split("/").at(-1);
      return route.fulfill({ json: { imageId, width: 24, height: 24 } });
    }
    reading.resolve();
    await stored.promise;
    return route.fulfill({ contentType: "image/svg+xml", body: svg });
  });
  await page.goto(url);
  await page.getByRole("textbox", { name: "Message" }).evaluate((input, svg) => {
    const clipboardData = new DataTransfer();
    clipboardData.items.add(new File([svg], "dot.svg", { type: "image/svg+xml" }));
    input.dispatchEvent(
      new ClipboardEvent("paste", { clipboardData, bubbles: true, cancelable: true }),
    );
  }, svg);
  const card = page.locator(".draft-image-card");
  const thumbnail = card.locator("img");
  await thumbnail.evaluate((image) => (image as HTMLImageElement).decode());
  const before = await card.boundingBox();
  const preview = await thumbnail.getAttribute("src");
  assert.ok(preview);
  const uploading = page.getByRole("progressbar", { name: "Uploading image" });
  assert.ok(await uploading.isVisible());
  const canRead = (url: string) =>
    page.evaluate(async (url) => {
      const image = new Image();
      image.src = url;
      return image.decode().then(
        () => true,
        () => false,
      );
    }, url);
  uploaded.resolve();
  await reading.promise;
  await afterPaint(page);
  assert.equal(await thumbnail.count(), 1, "the upload acknowledgement left an empty card");
  assert.equal(await thumbnail.getAttribute("src"), preview);
  assert.equal(await uploading.count(), 0);
  assert.ok(await page.getByRole("button", { name: "Send", exact: true }).isEnabled());
  assert.ok(await canRead(preview));
  assert.deepEqual(await card.boundingBox(), before);
  stored.resolve();
  await page
    .getByAltText("Attached image")
    .evaluate((image) => (image as HTMLImageElement).decode());
  const replacement = await thumbnail.getAttribute("src");
  assert.ok(replacement && replacement !== preview);
  assert.equal(await canRead(preview), false);
  assert.deepEqual(await card.boundingBox(), before);
  await page.getByRole("button", { name: "Remove image 1" }).click();
  await card.waitFor({ state: "detached" });
  assert.equal(await canRead(replacement), false);
});
