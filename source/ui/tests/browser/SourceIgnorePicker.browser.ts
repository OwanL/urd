import assert from "node:assert/strict";
import test from "node:test";
import { chromium, type Browser } from "playwright";
import { createServer } from "vite";

type Rules = { paths: string[]; includes: string[]; filenames: string[] };

async function openPicker(
  t: import("node:test").TestContext,
  initial: Rules,
  failSave = false,
  listingPaths = ["/work/a/AGENTS.md", "/work/b/guide.md"],
) {
  const server = await createServer({ configFile: false, server: { port: 0 }, appType: "custom" });
  let browser: Browser | undefined;
  t.after(async () => {
    await browser?.close();
    await server.close();
  });
  let rules = initial;
  const saves: Rules[] = [];
  server.middlewares.use((request, response, next) => {
    const json = (value: unknown) => {
      response.setHeader("Content-Type", "application/json");
      response.end(JSON.stringify(value));
    };
    if (request.url === "/api/preferences") {
      json({
        sourceIgnores: {
          instructions: rules.paths,
          instructionIncludes: rules.includes,
          filenames: rules.filenames,
        },
      });
    } else if (request.url === "/api/preferences/source-preview") {
      json({
        paths: listingPaths,
        filenames: ["AGENTS.md", "guide.md"],
        workingDirectory: "/work",
        eligibleCount: 2,
        estimatedTokens: 100,
        partial: false,
      });
    } else if (request.url === "/api/preferences/source-ignores") {
      let body = "";
      request.on("data", (chunk: Buffer) => (body += chunk.toString()));
      request.on("end", () => {
        const nextRules = JSON.parse(body) as Rules;
        saves.push(nextRules);
        if (failSave) {
          response.statusCode = 500;
          json({ error: "save failed" });
        } else {
          rules = nextRules;
          json({});
        }
      });
    } else if (request.url === "/source-ignore-test") {
      response.setHeader("Content-Type", "text/html");
      response.end(
        '<!doctype html><script type="module" src="/tests/browser/SourceIgnorePickerFixture.tsx"></script>',
      );
    } else next();
  });
  await server.listen();
  browser = await chromium.launch();
  const page = await browser.newPage();
  await page.goto(`${server.resolvedUrls!.local[0]}source-ignore-test`);
  await page.getByRole("region", { name: "Sources" }).waitFor();
  return { page, saves };
}

void test("mixed location rules can be included by keyboard", async (t) => {
  const { page, saves } = await openPicker(t, {
    paths: ["/work"],
    includes: ["/work/b"],
    filenames: [],
  });
  const root = page.getByRole("treeitem", { name: "work", exact: true });
  assert.equal(await root.getAttribute("aria-checked"), "mixed");
  await root.press("Space");
  await root.and(page.locator('[aria-checked="true"]:not([aria-disabled="true"])')).waitFor();
  assert.deepEqual(saves[0], { category: "instructions", paths: [], includes: [], filenames: [] });
});

void test("filename exclusions block individual files and missing rules remain removable", async (t) => {
  const { page, saves } = await openPicker(t, {
    paths: ["/missing"],
    includes: [],
    filenames: ["AGENTS.md"],
  });
  await page.getByRole("button", { name: "Expand a" }).click();
  const file = page.getByRole("treeitem", { name: "AGENTS.md", exact: true });
  assert.equal(await file.getAttribute("aria-checked"), "false");
  assert.equal(await file.getAttribute("aria-disabled"), "true");
  assert.equal(await file.getAttribute("aria-description"), "Excluded by filename");
  await file.press("Space");
  assert.equal(saves.length, 0);

  const missing = page.getByRole("treeitem", { name: "/missing", exact: true });
  assert.equal(await missing.getAttribute("aria-checked"), "false");
  await missing.press("Space");
  await missing.waitFor({ state: "detached" });
  const previous = page.getByRole("treeitem", { name: "b", exact: true });
  assert.equal(await previous.evaluate((element) => element === document.activeElement), true);

  const root = page.getByRole("treeitem", { name: "work", exact: true });
  await root.and(page.locator('[aria-checked="mixed"]:not([aria-disabled="true"])')).waitFor();
  await root.press("Space");
  await root.and(page.locator('[aria-checked="false"]:not([aria-disabled="true"])')).waitFor();
  assert.deepEqual(saves, [
    { category: "instructions", paths: [], includes: [], filenames: ["AGENTS.md"] },
    { category: "instructions", paths: ["/work"], includes: [], filenames: ["AGENTS.md"] },
  ]);
});

void test("removing the sole missing path focuses the Sources region", async (t) => {
  const { page } = await openPicker(
    t,
    { paths: ["/missing"], includes: [], filenames: [] },
    false,
    [],
  );
  const missing = page.getByRole("treeitem", { name: "/missing", exact: true });
  await missing.press("Space");
  await missing.waitFor({ state: "detached" });
  const sources = page.getByRole("region", { name: "Sources" });
  await page.waitForFunction(
    (element) => document.activeElement === element,
    await sources.elementHandle(),
  );
  assert.equal(await sources.evaluate((element) => element === document.activeElement), true);
});

void test("failed saves roll back the selection and show an error", async (t) => {
  const { page } = await openPicker(t, { paths: [], includes: [], filenames: [] }, true);
  const root = page.getByRole("treeitem", { name: "work", exact: true });
  await root.locator(".file-tree-check").first().click();
  await page.getByRole("alert").getByText("Could not confirm the save.").waitFor();
  assert.equal(await root.getAttribute("aria-checked"), "true");
});
