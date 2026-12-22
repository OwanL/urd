import assert from "node:assert/strict";
import test from "node:test";
import { viteBrowserFixture } from "../support/ViteBrowserFixture.ts";

const fixture = viteBrowserFixture("CompactionSliderFixture");

void test("a compaction drag previews values but commits only on release", async (t) => {
  const page = await fixture.newPage(t, { viewport: { width: 720, height: 500 } });
  await page.goto(await fixture.url());
  const slider = page.getByRole("slider", { name: "Compaction trigger" });
  await slider.waitFor();
  const commits = page.getByRole("status", { name: "Committed values" });
  const bounds = await slider.boundingBox();
  assert.ok(bounds);
  const y = bounds.y + bounds.height / 2;
  await page.mouse.move(bounds.x + bounds.width * 0.42, y);
  await page.mouse.down();
  await page.mouse.move(bounds.x + bounds.width * 0.75, y, { steps: 6 });
  const value = Number(await slider.inputValue());
  assert.ok(value > 200_000 && value < 300_000);
  assert.equal(await commits.textContent(), "");
  await page.mouse.up();
  await commits.filter({ hasText: String(value) }).waitFor();
  assert.equal(await commits.textContent(), String(value));

  await slider.press("ArrowLeft");
  const expected = `${value},${value - 5_000}`;
  await commits.filter({ hasText: expected }).waitFor();
  assert.equal(await commits.textContent(), expected);
});
