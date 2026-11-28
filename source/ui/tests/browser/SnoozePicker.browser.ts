import assert from "node:assert/strict";
import test from "node:test";
import { chromium, type Browser } from "playwright";
import { createServer } from "vite";

void test("snooze sliders preview keyboard changes and submit the exact return time only on confirmation", async (t) => {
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
  });
  await context.clock.install({ time: new Date("2026-01-15T12:34:00.000Z") });
  const page = await context.newPage();
  await page.goto(`${server.resolvedUrls!.local[0]}snooze-picker-test`);

  const picker = page.getByRole("dialog", { name: "Snooze Test chat" });
  const days = picker.getByRole("slider", { name: "Days" });
  const hours = picker.getByRole("slider", { name: "Hours" });
  const minutes = picker.getByRole("slider", { name: "Minutes" });
  const snooze = picker.getByRole("button", { name: "Snooze", exact: true });
  await minutes.waitFor();
  assert.equal(await days.getAttribute("max"), "365");
  assert.equal(await hours.getAttribute("max"), "23");
  assert.equal(await minutes.getAttribute("max"), "59");
  assert.equal(await page.getByLabel("Snooze calls").textContent(), "");

  const preview = picker.locator("output");
  const initialPreview = await preview.textContent();
  await minutes.press("ArrowRight");
  assert.notEqual(await preview.textContent(), initialPreview);
  assert.equal(await page.getByLabel("Snooze calls").textContent(), "");

  await snooze.click();
  await page.getByLabel("Completed snoozes").filter({ hasText: "1" }).waitFor();
  assert.equal(await page.getByLabel("Snooze calls").textContent(), "2026-01-16T09:01:00.000Z");

  await days.press("End");
  assert.equal(await days.inputValue(), "365");
  assert.equal(await hours.inputValue(), "0");
  assert.equal(await minutes.inputValue(), "0");
  await days.press("Home");
  assert.equal(await snooze.isDisabled(), true);
  assert.equal(await page.getByLabel("Snooze calls").textContent(), "2026-01-16T09:01:00.000Z");
});
