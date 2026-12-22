import assert from "node:assert/strict";
import test from "node:test";
import { viteBrowserFixture } from "../../../support/ViteBrowserFixture.ts";

const fixture = viteBrowserFixture("TabAgentMetricsFixture");

void test("Live agents keeps its wheel offset through polling and resize", async (t) => {
  const page = await fixture.newPage(t, { viewport: { width: 800, height: 480 } });
  page.setDefaultTimeout(5_000);
  await page.clock.install();
  await page.goto(await fixture.url("?many-agents"));
  await page.getByRole("tab", { name: "Parent chat" }).hover();
  const menu = page.getByRole("dialog", { name: "Agents in Parent chat" });
  await menu.hover();
  const first = menu.getByRole("button", { name: /^Agent 0,/ });
  const initialLabel = (await first.getAttribute("aria-label"))!;
  await page.mouse.wheel(0, 270);
  await page.waitForFunction(
    () => document.querySelector(".tab-subagents-popover")?.scrollTop === 270,
  );
  await page.clock.fastForward(2_000);
  await menu
    .getByRole("button", { name: initialLabel, exact: true })
    .waitFor({ state: "detached" });
  assert.equal(await menu.evaluate((element) => element.scrollTop), 270);

  await page.setViewportSize({ width: 800, height: 400 });
  await page.waitForFunction(() => {
    const menu = document.querySelector(".tab-subagents-popover");
    return menu && menu.getBoundingClientRect().bottom <= window.innerHeight;
  });
  assert.equal(await menu.evaluate((element) => element.scrollTop), 270);
});

void test("Live agents is keyboard accessible and keeps child metrics on one line", async (t) => {
  const page = await fixture.newPage(t, { viewport: { width: 320, height: 480 } });
  page.setDefaultTimeout(5_000);
  const tab = page.getByRole("tab", { name: "Parent chat" });
  await page.goto(await fixture.url());
  await tab.press("Shift+F10");
  const actions = page.getByRole("menu", { name: "Parent chat actions" });
  assert.ok(await actions.getByRole("menuitem", { name: "Snooze…" }).isDisabled());
  await actions.getByRole("menuitem", { name: "Live agents" }).press("Enter");

  const menu = page.getByRole("dialog", { name: "Agents in Parent chat" });
  const child = menu.getByRole("button", { name: /Model: GPT-6-Luna \(small bucket\)/ });
  const nested = menu.getByRole("button", { name: /Model: GPT-6\.1 Terra \(medium bucket\)/ });
  const large = menu.getByRole("button", { name: /Model: GPT-6\.1 Sol \(large bucket\)/ });
  assert.match(await child.innerText(), /Luna\s+·\s+1m 05s\s+·\s+~\$0\.08/);
  assert.match(await nested.innerText(), /Terra\s+·\s+12s/);
  assert.match(await large.innerText(), /Sol\s+·\s+≥42s/);
  await page.waitForFunction(() => {
    const rect = document.querySelector(".tab-subagents-popover")?.getBoundingClientRect();
    return rect && rect.left >= 0 && rect.right <= window.innerWidth;
  });
  const rows = await menu.getByRole("button").evaluateAll((entries) => {
    const canvas = document.createElement("canvas").getContext("2d")!;
    return entries.map((row) => {
      const { top, right, bottom, height } = row.getBoundingClientRect();
      const title = row.querySelector(".tab-subagent-title")!.getBoundingClientRect();
      const model = row.querySelector(".tab-subagent-model")!;
      canvas.fillStyle = getComputedStyle(model).color;
      canvas.fillRect(0, 0, 1, 1);
      const [red, , blue] = canvas.getImageData(0, 0, 1, 1).data;
      const metrics = [...row.querySelectorAll(".tab-subagent-metric")];
      return {
        fits:
          height <= 31 &&
          [title, ...[model, ...metrics].map((part) => part.getBoundingClientRect())].every(
            (part) => part.top >= top && part.right <= right && part.bottom <= bottom,
          ),
        titleLeft: title.left,
        warmth: red! - blue!,
      };
    });
  });
  assert.ok(
    rows.every(({ fits }) => fits),
    "each row fits on one line",
  );
  assert.ok(rows[1]!.titleLeft > rows[0]!.titleLeft, "the nested agent remains indented");
  const [smallWarmth, mediumWarmth, largeWarmth] = rows.map(({ warmth }) => warmth);
  assert.equal(smallWarmth, 0, "small models use neutral gray");
  assert.ok(mediumWarmth! > 0 && largeWarmth! > mediumWarmth!, "warm tint increases by bucket");

  await nested.press("Enter");
  await page.locator("output").getByText("nested", { exact: true }).waitFor();
  await menu.waitFor({ state: "hidden" });
});
