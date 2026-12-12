import { chromium } from "playwright";
import { startFixtureServer } from "./BrowserFixtureServer.ts";

const resources = new AsyncDisposableStack();

export async function globalSetup() {
  await using startup = new AsyncDisposableStack();
  const fixtures = await startFixtureServer();
  startup.defer(fixtures.close);
  const browser = await chromium.launchServer({ host: "127.0.0.1" });
  startup.defer(() => browser.close());
  // Node passes these to the isolated test-file workers, which own their own browser contexts.
  process.env.URD_UI_TEST_FIXTURES = fixtures.origin;
  process.env.URD_UI_TEST_CHROMIUM = browser.wsEndpoint();
  const running = startup.move();
  resources.use(running);
}

export async function globalTeardown() {
  await resources.disposeAsync();
}
