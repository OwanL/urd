import { after } from "node:test";
import { fileURLToPath } from "node:url";
import { createServer, type ViteDevServer } from "vite";
import { chromiumFixture } from "./ChromiumFixture.ts";

const browser = chromiumFixture();
const fixtures = new Map<string, string>();
let server: Promise<ViteDevServer> | undefined;

after(async () => {
  // Startup closes the server on error; tests awaiting it report the failure.
  const instance = await server?.catch(() => undefined);
  await instance?.close();
});

async function startServer() {
  const instance = await createServer({
    root: fileURLToPath(new URL("../../", import.meta.url)),
    configFile: false,
    appType: "custom",
    optimizeDeps: { noDiscovery: true },
    server: { host: "127.0.0.1", port: 0, watch: null, ws: false },
  });
  instance.middlewares.use((request, response, next) => {
    const path = request.url?.split("?", 1)[0];
    const document = path && fixtures.get(path);
    if (!document) return next();
    response.setHeader("Content-Type", "text/html");
    response.end(document);
  });
  try {
    return await instance.listen();
  } catch (error) {
    await instance.close();
    throw error;
  }
}

// Each Node test file (or small group of fixture cases) owns one Vite server and
// one Chromium process. A test owns its own page/context, even in a shared group.
export function viteBrowserFixture(entry: string, options?: { mobileViewport?: boolean }) {
  const path = `/__fixture/${entry}`;
  const viewport = options?.mobileViewport
    ? '<meta name="viewport" content="width=device-width, initial-scale=1">'
    : "";
  fixtures.set(
    path,
    `<!doctype html>${viewport}<script type="module" src="/tests/browser/${entry}.tsx"></script>`,
  );
  return {
    ...browser,
    async url(suffix = "") {
      const instance = await (server ??= startServer());
      return new URL(`${path}${suffix}`, instance.resolvedUrls!.local[0]).href;
    },
  };
}
