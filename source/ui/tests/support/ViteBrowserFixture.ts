import { after } from "node:test";
import { chromiumFixture } from "./ChromiumFixture.ts";

const browser = chromiumFixture();
const startLocalServer = async () =>
  (await import("./BrowserFixtureServer.ts")).startFixtureServer();
let server: ReturnType<typeof startLocalServer> | undefined;

after(async () => {
  // Standalone test files own their own fixture server.
  const instance = await server?.catch(() => undefined);
  await instance?.close();
});

export function viteBrowserFixture(entry: string, options?: { mobileViewport?: boolean }) {
  const path = `/__fixture/${options?.mobileViewport ? "mobile/" : ""}${entry}`;
  return {
    ...browser,
    path,
    async url(suffix = "") {
      const origin =
        process.env.URD_UI_TEST_FIXTURES ?? (await (server ??= startLocalServer())).origin;
      return new URL(`${path}${suffix}`, origin).href;
    },
  };
}
