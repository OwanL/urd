import assert from "node:assert/strict";
import test from "node:test";
import { chatId, startMembershipHost } from "../workspace/WorkspaceMembershipHost.ts";

void test("LAN sharing shows a trust warning and toggles directly", async (t) => {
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
  await page.getByText("Only use on trusted networks").waitFor();
  await toggle.click();
  await toggle.getByText("On").waitFor();
  await toggle.click();
  await toggle.getByText("Off").waitFor();
  assert.deepEqual(changes, [true, false]);
});
