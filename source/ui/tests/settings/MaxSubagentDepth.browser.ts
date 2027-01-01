import assert from "node:assert/strict";
import test from "node:test";
import { viteBrowserFixture } from "../support/ViteBrowserFixture.ts";

const fixture = viteBrowserFixture("MaxSubagentDepthFixture");
const depthPage = fixture.serialPage();

void test("max subagent depth keeps slider values and peer edits coherent", async () => {
  const page = await depthPage();
  await page.goto(await fixture.url());
  const slider = page.getByRole("slider", { name: "Max subagent depth" });
  const saved = page.getByRole("status", { name: "Saved value" });
  const commits = page.getByRole("status", { name: "Committed values" });
  await slider.waitFor();
  assert.equal(await slider.inputValue(), "8");
  assert.equal(await slider.getAttribute("aria-valuetext"), "12");
  assert.equal(await saved.textContent(), "12");
  assert.match((await slider.getAttribute("aria-description")) ?? "", /main agent is not counted/i);

  await slider.press("ArrowLeft");
  await page.waitForFunction(
    () => document.querySelector('[aria-label="Saved value"]')?.textContent === "7",
  );
  assert.equal(await slider.inputValue(), "7");
  assert.equal(await slider.getAttribute("aria-valuetext"), "7");
  assert.equal(await commits.textContent(), "7");

  await slider.press("End");
  await page.waitForFunction(
    () => document.querySelector('[aria-label="Saved value"]')?.textContent === "2147483647",
  );
  assert.equal(await slider.inputValue(), "9");
  assert.equal(await slider.getAttribute("aria-valuetext"), "Unlimited");
  assert.equal(await commits.textContent(), "7,2147483647");

  await slider.press("Home");
  await page.waitForFunction(
    () => document.querySelector('[aria-label="Saved value"]')?.textContent === "0",
  );
  assert.equal(await slider.inputValue(), "0");
  assert.equal(await slider.getAttribute("aria-valuetext"), "Off");
  assert.equal(await commits.textContent(), "7,2147483647,0");

  await page.getByRole("button", { name: "Toggle failure" }).click();
  await slider.press("ArrowRight");
  await page.getByText("Save failed.", { exact: true }).waitFor();
  assert.equal(await saved.textContent(), "0");
  assert.equal(await slider.inputValue(), "0");
  assert.equal(await slider.getAttribute("aria-valuetext"), "Off");
  assert.equal(await commits.textContent(), "7,2147483647,0,1");

  await page.getByRole("button", { name: "Toggle failure" }).click();
  const bounds = await slider.boundingBox();
  assert.ok(bounds);
  await page.mouse.move(bounds.x + bounds.width / 2, bounds.y + bounds.height / 2);
  await page.mouse.down();
  await page.getByRole("button", { name: "Peer edit" }).dispatchEvent("click");
  const peerSaved = page.getByRole("status", { name: "Saved value" });
  await peerSaved.filter({ hasText: "3" }).waitFor();
  await page.mouse.up();
  await page.getByText("Stale selection.").waitFor();
  assert.equal(await peerSaved.textContent(), "3");
  assert.equal(await slider.inputValue(), "3");
});
