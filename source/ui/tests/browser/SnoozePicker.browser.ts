import assert from "node:assert/strict";
import test from "node:test";
import { chromium, type Browser, type Locator } from "playwright";
import { createServer } from "vite";

async function value(wheel: Locator, expected: number) {
  await wheel
    .page()
    .waitForFunction(
      ([label, value]) =>
        document
          .querySelector(`[role="spinbutton"][aria-label="${label}"]`)
          ?.getAttribute("aria-valuenow") === String(value),
      [await wheel.getAttribute("aria-label"), expected] as const,
    );
}

void test("snooze wheels stop independently and confirm the displayed deadline once", async (t) => {
  const server = await createServer({ configFile: false, server: { port: 0 }, appType: "custom" });
  let browser: Browser | undefined;
  t.after(async () => {
    await browser?.close();
    await server.close();
  });
  server.middlewares.use((request, response, next) => {
    if (request.url !== "/snooze-picker-test") return next();
    response.setHeader("Content-Type", "text/html");
    response.end(
      '<!doctype html><script type="module" src="/tests/browser/SnoozePickerFixture.tsx"></script>',
    );
  });
  await server.listen();
  browser = await chromium.launch();
  const context = await browser.newContext({
    viewport: { width: 720, height: 500 },
    timezoneId: "UTC",
    locale: "en-US",
    reducedMotion: "reduce",
    hasTouch: true,
  });
  await context.clock.setFixedTime(new Date("2026-01-15T12:34:00.000Z"));
  const page = await context.newPage();
  page.setDefaultTimeout(5_000);
  await page.goto(`${server.resolvedUrls!.local[0]}snooze-picker-test`);
  const picker = page.getByRole("dialog", { name: "Snooze Test chat" });
  const days = picker.getByRole("spinbutton", { name: "Days" });
  const hours = picker.getByRole("spinbutton", { name: "Hours" });
  const minutes = picker.getByRole("spinbutton", { name: "Minutes" });
  const snooze = picker.getByRole("button", { name: "Snooze", exact: true });
  await minutes.waitFor();
  await value(days, 0);
  await value(hours, 20);
  await value(minutes, 26);
  assert.match((await picker.locator("output").textContent())!, /tomorrow at 9:00 AM/i);
  assert.equal(await snooze.evaluate((element) => element === document.activeElement), true);
  for (const [wheel, maximum] of [
    [days, 365],
    [hours, 23],
    [minutes, 59],
  ] as const) {
    assert.equal(await wheel.getAttribute("aria-valuemin"), "0");
    assert.equal(await wheel.getAttribute("aria-valuemax"), String(maximum));
  }

  await hours.press("Home");
  await hours.press("ArrowDown");
  await value(hours, 0);
  await value(days, 0);
  await hours.press("PageUp");
  await value(hours, 10);
  await hours.press("PageDown");
  await value(hours, 0);
  await hours.press("End");
  await hours.press("ArrowUp");
  await value(hours, 23);
  await value(days, 0);
  await minutes.press("Home");
  await minutes.press("ArrowDown");
  await value(minutes, 0);
  await value(hours, 23);
  await minutes.press("End");
  await minutes.press("ArrowUp");
  await value(minutes, 59);
  await value(hours, 23);
  await minutes.press("PageDown");
  await value(minutes, 49);
  await minutes.press("PageUp");
  await value(minutes, 59);

  await minutes.press("Home");
  const bounds = await minutes.boundingBox();
  assert.ok(bounds);
  await page.mouse.move(bounds.x + bounds.width / 2, bounds.y + bounds.height / 2);
  await page.mouse.down();
  await page.mouse.move(bounds.x + bounds.width / 2, bounds.y + bounds.height / 2 - 50, {
    steps: 5,
  });
  await page.mouse.up();
  await value(minutes, 2);
  await page.mouse.wheel(0, 75);
  await minutes.page().waitForFunction(() => {
    const wheel = document.querySelector<HTMLElement>('[role="spinbutton"][aria-label="Minutes"]');
    return wheel !== null && wheel.scrollTop >= 125;
  });
  // Confirm as soon as native scrolling moves, without waiting for the snap timer.
  await snooze.click();
  const calls = page.getByLabel("Snooze calls");
  await calls.filter({ hasText: "2026-01-16T11:39:00.000Z" }).waitFor();
  await page.getByRole("button", { name: "Complete request" }).click();
  await page.getByLabel("Completed snoozes").filter({ hasText: "1" }).waitFor();
  await value(minutes, 5);
  await value(hours, 23);

  await minutes.press("Home");
  const touch = await context.newCDPSession(page);
  const x = bounds.x + bounds.width / 2;
  const y = bounds.y + bounds.height / 2;
  await touch.send("Input.dispatchTouchEvent", {
    type: "touchStart",
    touchPoints: [{ x, y: y + 30 }],
  });
  for (const offset of [20, 10, 0, -10, -20, -30]) {
    await touch.send("Input.dispatchTouchEvent", {
      type: "touchMove",
      touchPoints: [{ x, y: y + offset }],
    });
  }
  await touch.send("Input.dispatchTouchEvent", { type: "touchEnd", touchPoints: [] });
  await page.waitForFunction(
    () =>
      Number(
        document
          .querySelector('[role="spinbutton"][aria-label="Minutes"]')
          ?.getAttribute("aria-valuenow"),
      ) > 0,
  );
  await value(hours, 23);

  await days.press("End");
  await value(days, 365);
  await value(hours, 0);
  await value(minutes, 0);
  assert.match((await picker.locator("output").textContent())!, /Jan 15, 2027 at 12:34 PM/i);
  await minutes.focus();
  await page.keyboard.press("Tab");
  assert.equal(await snooze.evaluate((element) => element === document.activeElement), true);
  await page.keyboard.press("Enter");
  await calls.filter({ hasText: "2027-01-15T12:34:00.000Z" }).waitFor();
  await page.keyboard.press("Enter");
  const expectedCalls = "2026-01-16T11:39:00.000Z,2027-01-15T12:34:00.000Z";
  assert.equal(await calls.textContent(), expectedCalls);
  await page.getByRole("button", { name: "Complete request" }).click();
  await page.getByLabel("Completed snoozes").filter({ hasText: "2" }).waitFor();
  assert.equal(await calls.textContent(), expectedCalls);
});
