import assert from "node:assert/strict";
import test from "node:test";
import { chatId, startMembershipHost } from "../workspace/WorkspaceMembershipHost.ts";

void test("LAN sharing requires confirmation to enable but not to disable", async (t) => {
  const id = chatId(1);
  const host = await startMembershipHost(t, [id]);
  const { page, url } = await host.view(id);
  const changes: boolean[] = [];
  await page.route("**/api/hosting/lan", (route) => {
    const request = route.request();
    if (request.method() === "POST") changes.push(request.postDataJSON().enabled);
    const enabled = changes.at(-1) ?? false;
    return route.fulfill({
      json: { enabled, remembered: enabled, origins: [], startupError: null },
    });
  });
  await page.goto(url);
  await page.getByRole("button", { name: "Settings", exact: true }).click();
  const toggle = page.getByRole("switch", { name: "LAN sharing" });
  const dialog = page.getByRole("dialog", { name: "Enable LAN sharing?" });
  const cancel = dialog.getByRole("button", { name: "Cancel" });
  await toggle.click();
  await dialog.getByText(/trusted network/).waitFor();
  assert.ok(await cancel.evaluate((button) => button === document.activeElement));
  await page.keyboard.press("Escape");
  await dialog.waitFor({ state: "hidden" });
  assert.ok(await toggle.evaluate((button) => button === document.activeElement));
  await toggle.press("Space");
  await cancel.click();
  await toggle.click();
  assert.deepEqual(changes, []);
  await dialog.getByRole("button", { name: "Enable sharing" }).click();
  await toggle.getByText("On").waitFor();
  await toggle.click();
  await toggle.getByText("Off").waitFor();
  assert.deepEqual(changes, [true, false]);
});
