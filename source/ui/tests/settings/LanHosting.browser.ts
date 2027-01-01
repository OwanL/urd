import assert from "node:assert/strict";
import test from "node:test";
import decodeQR from "qr/decode.js";
import { chatId, startMembershipHost } from "../workspace/WorkspaceMembershipHost.ts";

void test("LAN sharing warns on trust, toggles directly and exposes selected addresses", async (t) => {
  const id = chatId(1);
  const host = await startMembershipHost(t, [id]);
  const { page, url } = await host.view(id);
  const changes: boolean[] = [];
  const first = "http://192.168.1.42:8765";
  const second = "http://10.0.0.12:8765";
  await page.route("**/api/hosting/lan", (route) => {
    const request = route.request();
    if (request.method() === "POST") changes.push(request.postDataJSON().enabled);
    const enabled = changes.at(-1) ?? false;
    return route.fulfill({
      json: {
        enabled,
        remembered: enabled,
        origins: enabled ? [first, second] : [],
        startupError: null,
      },
    });
  });
  await page.goto(url);
  await page.getByRole("button", { name: "Settings", exact: true }).click();
  const toggle = page.getByRole("switch", { name: "LAN sharing" });
  await page.getByText("Only use on trusted networks").waitFor();
  await toggle.click();
  await toggle.getByText("On").waitFor();
  await page.evaluate(() => {
    navigator.clipboard.writeText = async (text) => {
      document.body.dataset.copied = text;
    };
  });
  await page.getByRole("button", { name: `Copy ${second}` }).click();
  assert.equal(await page.locator("body").getAttribute("data-copied"), second);
  const dialog = page.getByRole("dialog", { name: "LAN sharing QR code" });
  assert.equal(await dialog.count(), 0);
  const trigger = page.getByRole("button", { name: `Show QR code for ${second}` });
  await trigger.click();
  await dialog.getByText(second, { exact: true }).waitFor();
  const image = dialog.getByRole("img");
  const pixels = await image.evaluate(async (node: HTMLImageElement) => {
    await node.decode();
    const canvas = document.createElement("canvas");
    const width = (canvas.width = node.width);
    const height = (canvas.height = node.height);
    const ctx = canvas.getContext("2d")!;
    ctx.drawImage(node, 0, 0, width, height);
    return { width, height, data: Array.from(ctx.getImageData(0, 0, width, height).data) };
  });
  assert.equal(decodeQR({ ...pixels, data: Uint8Array.from(pixels.data) }), second);
  await page.keyboard.press("Escape");
  await dialog.waitFor({ state: "detached" });
  assert.ok(await trigger.evaluate((button) => document.activeElement === button));
  await toggle.click();
  await toggle.getByText("Off").waitFor();
  assert.deepEqual(changes, [true, false]);
});
