import type { ServerResponse } from "node:http";
import { globSync } from "node:fs";
import type { TestContext } from "node:test";
import { basename, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { build } from "vite";
import { startHttpServer, type HttpRequest } from "./HttpTestServer.ts";

const root = fileURLToPath(new URL("../../", import.meta.url));

// Isolated contexts can't share an HTTP cache. A multi-entry build makes each
// workspace load fetch over 100 shared chunks. Bundle each fixture once on demand.
async function bundle(entry: string, assets: Map<string, string | Uint8Array>) {
  const built = await build({
    root,
    configFile: false,
    publicDir: false,
    logLevel: "warn",
    build: {
      write: false,
      minify: false,
      rolldownOptions: { input: resolve(root, entry) },
    },
  });
  if (!("output" in built)) throw new Error("Expected one fixture bundle");
  for (const file of built.output)
    assets.set(file.fileName, file.type === "chunk" ? file.code : file.source);
  const script = built.output.find((file) => file.type === "chunk" && file.isEntry);
  if (!script) throw new Error(`Missing entry script for ${entry}`);
  const styles = [...(script.viteMetadata?.importedCss ?? [])]
    .map((css) => `<link rel="stylesheet" href="/${css}">`)
    .join("");
  return `${styles}<script type="module" src="/${script.fileName}"></script>`;
}

// Local API hosts can serve the same bundles on their own origin without proxying assets.
const serveFixture = fixtureHandler();

function fixtureHandler(): Parameters<typeof startHttpServer>[0] {
  const entries = new Map<string, string>();
  for (const entry of globSync("tests/**/*Fixture.tsx", { cwd: root })) {
    const name = basename(entry, ".tsx");
    const previous = entries.get(name);
    if (previous)
      throw new Error(
        `Duplicate browser fixture: ${previous} and ${entry}. Give each fixture a distinct name.`,
      );
    entries.set(name, entry);
  }
  const bundles = new Map<string, Promise<string>>();
  const assets = new Map<string, string | Uint8Array>();
  return (request, response) => {
    const { pathname } = new URL(request.url, "http://127.0.0.1");
    const fixture = /^\/__fixture\/(mobile\/)?([A-Z][A-Za-z0-9]+Fixture)$/u.exec(pathname);
    if (fixture) {
      const [, mobile, name] = fixture;
      const entry = entries.get(name!);
      if (!entry) return response.writeHead(404).end();
      const viewport = mobile
        ? '<meta name="viewport" content="width=device-width, initial-scale=1, interactive-widget=resizes-content">'
        : "";
      const content = bundles.get(entry) ?? bundle(entry, assets);
      bundles.set(entry, content);
      void content
        .then((html) => {
          response.setHeader("Content-Type", "text/html");
          response.end(`<!doctype html>${viewport}${html}`);
        })
        .catch((error: Error) => {
          console.error(`Failed to serve ${entry}`, error);
          response.destroy(error);
        });
      return;
    }
    const asset = assets.get(pathname.slice(1));
    if (asset === undefined) return response.writeHead(404).end();
    const contentType = pathname.endsWith(".css")
      ? "text/css"
      : pathname.endsWith(".js")
        ? "text/javascript"
        : pathname.endsWith(".svg")
          ? "image/svg+xml"
          : "application/octet-stream";
    // Serial cases load fresh documents but can reuse the content-hashed bundle.
    response.setHeader("Cache-Control", "private, max-age=3600, immutable");
    response.setHeader("Content-Type", contentType);
    return response.end(asset);
  };
}

export async function startFixtureServer() {
  const server = await startHttpServer(serveFixture);
  return { origin: server.origin.origin, close: server.close };
}

// A fresh origin owns the case's API and storage. Serve bundles directly so
// Playwright need not intercept every request just to mock the API.
export async function fixtureWithApi(
  t: TestContext,
  path: string,
  respond: (url: URL, request: HttpRequest, response: ServerResponse) => void,
) {
  const server = await startHttpServer((request, response) => {
    const url = new URL(request.url, server.origin);
    if (url.pathname.startsWith("/api/")) respond(url, request, response);
    else serveFixture(request, response);
  });
  t.after(() => server.close());
  return new URL(path, server.origin).href;
}
