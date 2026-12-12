import { after, type TestContext } from "node:test";
import { chromium, type Browser, type BrowserContextOptions, type LaunchOptions } from "playwright";

export function chromiumFixture(options?: LaunchOptions) {
  let browser: Promise<Browser> | undefined;
  const shared = options === undefined ? process.env.URD_UI_TEST_CHROMIUM : undefined;
  const launch = () => (browser ??= shared ? chromium.connect(shared) : chromium.launch(options));
  after(async () => {
    // A failed launch is already reported by the test awaiting it.
    const instance = await browser?.catch(() => undefined);
    await instance?.close();
  });

  return {
    async newPage(t: Pick<TestContext, "after">, options?: BrowserContextOptions) {
      // Browser.newPage owns an isolated context and closes it with the page.
      const page = await (await launch()).newPage(options);
      t.after(() => page.close());
      return page;
    },
    async newContext(t: Pick<TestContext, "after">, options?: BrowserContextOptions) {
      const context = await (await launch()).newContext(options);
      t.after(() => context.close());
      return context;
    },
  };
}
