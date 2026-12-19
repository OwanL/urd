import { globSync } from "node:fs";
import { resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { build, type Manifest } from "vite";
import { startHttpServer } from "./HttpTestServer.ts";

function stylesFor(manifest: Manifest, entry: string) {
  const visited = new Set<string>();
  const styles = new Set<string>();
  function visit(key: string) {
    if (visited.has(key)) return;
    visited.add(key);
    const chunk = manifest[key]!;
    for (const imported of chunk.imports ?? []) visit(imported);
    for (const css of chunk.css ?? []) styles.add(css);
  }
  visit(entry);
  return [...styles].map((css) => `<link rel="stylesheet" href="/${css}">`).join("");
}

export async function startFixtureServer() {
  const root = fileURLToPath(new URL("../../", import.meta.url));
  const entries = globSync("tests/browser/*Fixture.tsx", { cwd: root });
  // Bundle once: isolated browser contexts cannot share an HTTP cache, and fetching
  // each source module separately adds a network round trip to every fixture load.
  const built = await build({
    root,
    configFile: false,
    publicDir: false,
    logLevel: "warn",
    build: {
      write: false,
      minify: false,
      manifest: true,
      rolldownOptions: { input: entries.map((entry) => resolve(root, entry)) },
    },
  });
  if (!("output" in built)) throw new Error("Expected one set of fixture bundles");
  const assets = new Map(
    built.output.map((file) => [file.fileName, file.type === "chunk" ? file.code : file.source]),
  );
  const manifestSource = assets.get(".vite/manifest.json");
  if (typeof manifestSource !== "string") throw new Error("Fixture manifest missing");
  const manifest = JSON.parse(manifestSource) as Manifest;

  const server = await startHttpServer((request, response) => {
    const { pathname } = new URL(request.url, "http://127.0.0.1");
    const fixture = /^\/__fixture\/(mobile\/)?([A-Z][A-Za-z0-9]+Fixture)$/u.exec(pathname);
    if (fixture) {
      const [, mobile, name] = fixture;
      const entry = `tests/browser/${name}.tsx`;
      const chunk = manifest[entry];
      if (!chunk) return response.writeHead(404).end();
      const viewport = mobile
        ? '<meta name="viewport" content="width=device-width, initial-scale=1, interactive-widget=resizes-content">'
        : "";
      response.setHeader("Content-Type", "text/html");
      return response.end(
        `<!doctype html>${viewport}${stylesFor(manifest, entry)}<script type="module" src="/${chunk.file}"></script>`,
      );
    }
    const asset = assets.get(pathname.slice(1));
    if (asset === undefined) return response.writeHead(404).end();
    const contentType = pathname.endsWith(".css")
      ? "text/css"
      : pathname.endsWith(".js")
        ? "text/javascript"
        : "application/octet-stream";
    response.setHeader("Content-Type", contentType);
    return response.end(asset);
  });
  return { origin: server.origin.origin, close: server.close };
}
