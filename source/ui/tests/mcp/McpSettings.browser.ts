import assert from "node:assert/strict";
import { test } from "node:test";
import { viteBrowserFixture } from "../support/ViteBrowserFixture.ts";

const fixture = viteBrowserFixture("McpSettingsFixture");

void test("Stop tracking detaches the poll without cancelling the connection", async (t) => {
  const page = await fixture.newPage(t);
  const errors: string[] = [];
  const operations: string[] = [];
  page.on("pageerror", (error) => errors.push(error.message));
  await page.clock.install();
  const servers = "**/api/mcp-servers";
  await page.route(servers, (route) =>
    route.fulfill({ json: route.request().method() === "POST" ? { id: crypto.randomUUID() } : [] }),
  );
  await page.route("**/api/mcp-operations/*", (route) => {
    operations.push(route.request().method());
    return route.fulfill({ status: 503 });
  });
  await page.goto(await fixture.url());
  await page.getByText("No servers added.").waitFor();
  await page.getByRole("button", { name: /Add MCP/ }).click();
  await page.getByLabel("URL").fill("https://mcp.example");
  await page.getByRole("button", { name: "Connect", exact: true }).click();
  const stop = page.getByRole("button", { name: "Stop tracking", exact: true });
  await stop.waitFor();
  const refreshed = page.waitForResponse(servers);
  await stop.click();
  await page.getByText("Connection status unknown. Check the server list.").waitFor();
  assert.equal((await refreshed).request().method(), "GET");
  assert.equal(await stop.count(), 0);
  await page.clock.fastForward(3_500);
  assert.deepEqual(operations, ["GET"]);
  assert.deepEqual(errors, []);
});
