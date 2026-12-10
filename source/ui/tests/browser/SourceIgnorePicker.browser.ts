import assert from "node:assert/strict";
import test from "node:test";
import { chromium, type Browser } from "playwright";
import { createServer } from "vite";

type Rules = {
  instructions: string[];
  skills: string[];
  instructionIncludes: string[];
  skillIncludes: string[];
  filenames: string[];
};
type Command = {
  path: string;
  kind: string;
  included?: boolean;
  rule?: string;
  filename?: string;
  ignored?: boolean;
};

async function openPicker(
  t: import("node:test").TestContext,
  options: {
    rules?: Partial<Rules>;
    empty?: boolean;
    failSave?: boolean;
    holdBranch?: boolean;
    holdSave?: boolean;
  } = {},
) {
  const server = await createServer({ configFile: false, server: { port: 0 }, appType: "custom" });
  let browser: Browser | undefined;
  const held: (() => void)[] = [];
  t.after(async () => {
    for (const release of held) release();
    releaseSave?.();
    await browser?.close();
    await server.close();
  });
  const rules: Rules = {
    instructions: [],
    skills: [],
    instructionIncludes: [],
    skillIncludes: [],
    filenames: [],
    ...options.rules,
  };
  const saves: { endpoint: string; body: Command }[] = [];
  const reads: string[] = [];
  let sourceReads = 0;
  let branchAttempts = 0;
  let releaseSave: (() => void) | undefined;
  let saveReceived!: () => void;
  const saveStarted = new Promise<void>((resolve) => (saveReceived = resolve));
  const listing = (paths: string[]) => ({
    paths,
    eligibleCount: paths.length,
    estimatedTokens: 100,
    partial: false,
  });
  server.middlewares.use((request, response, next) => {
    const json = (value: unknown, status = 200) => {
      if (response.destroyed || response.writableEnded) return;
      response.statusCode = status;
      response.setHeader("Content-Type", "application/json");
      response.end(JSON.stringify(value));
    };
    const url = new URL(request.url ?? "/", "http://localhost");
    if (url.pathname === "/api/preferences/sources") {
      sourceReads++;
      json({
        workingDirectory: "/work",
        rules,
        instructions: listing(options.empty ? [] : ["/work/a/AGENTS.md", "/work/CLAUDE.md"]),
        skills: listing(options.empty ? [] : ["/work/a/SKILL.md", "/work/CLAUDE.md"]),
        filenames: ["AGENTS.md", "CLAUDE.md"],
      });
    } else if (url.pathname === "/api/files/directories") {
      const path = url.searchParams.get("path") ?? "";
      const after = url.searchParams.get("after");
      reads.push(`${path}:${after ?? ""}`);
      const reply = () => {
        const names =
          path === "/work" ? ["a", "empty"] : path === "/work/a" && after ? ["later"] : [];
        json({
          path,
          parentPath: "/work",
          directories: names.map((name) => ({ name, path: `${path}/${name}` })),
          truncated: false,
          nextCursor: path === "/work/a" && !after ? "page-2" : null,
        });
      };
      if (path === "/work/a" && !after && options.holdBranch) {
        branchAttempts++;
        if (branchAttempts === 1) held.push(() => json({ error: "listing failed" }, 500));
        else reply();
      } else reply();
    } else if (
      [
        "/api/preferences/source-selection",
        "/api/preferences/source-filename",
        "/api/preferences/source-path-rule/remove",
      ].includes(url.pathname)
    ) {
      let body = "";
      request.on("data", (chunk: Buffer) => (body += chunk.toString()));
      request.on("end", () => {
        const command = JSON.parse(body) as Command;
        saves.push({ endpoint: url.pathname, body: command });
        const finish = () => {
          if (options.failSave) return json({ error: "save failed" }, 500);
          if (url.pathname.endsWith("source-filename")) {
            rules.filenames = command.ignored
              ? [...rules.filenames, command.filename!]
              : rules.filenames.filter((name) => name !== command.filename);
          } else if (url.pathname.endsWith("/remove")) {
            const key =
              command.rule === "include"
                ? command.kind === "instructions"
                  ? "instructionIncludes"
                  : "skillIncludes"
                : (command.kind as "instructions" | "skills");
            rules[key] = rules[key].filter((path) => path !== command.path);
          } else {
            const kinds =
              command.kind === "directory"
                ? (["instructions", "skills"] as const)
                : [command.kind as "instructions" | "skills"];
            for (const kind of kinds) {
              const includeKey = kind === "instructions" ? "instructionIncludes" : "skillIncludes";
              rules[kind] = rules[kind].filter(
                (path) => path !== command.path && !path.startsWith(`${command.path}/`),
              );
              rules[includeKey] = rules[includeKey].filter(
                (path) => path !== command.path && !path.startsWith(`${command.path}/`),
              );
              if (!command.included) rules[kind].push(command.path);
            }
          }
          json({ sourceIgnores: rules });
        };
        if (options.holdSave) {
          releaseSave = () => {
            releaseSave = undefined;
            finish();
          };
          saveReceived();
        } else finish();
      });
    } else if (url.pathname === "/source-ignore-test") {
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
  return {
    page,
    saves,
    reads,
    sourceReads: () => sourceReads,
    releaseBranch: () => held.shift()?.(),
    releaseSave: () => releaseSave?.(),
    saveStarted,
  };
}

void test("root and empty folders remain selectable without eagerly reading children", async (t) => {
  const { page, saves, reads } = await openPicker(t, { empty: true });
  const tree = page.getByRole("tree", { name: "Sources" });
  const root = tree.getByRole("treeitem", { name: "work", exact: true });
  await tree.getByRole("treeitem", { name: "empty", exact: true }).waitFor();
  assert.deepEqual(reads, ["/work:"]);
  const emptyRead = page.waitForResponse((response) =>
    response.url().includes("path=%2Fwork%2Fempty"),
  );
  await page.getByRole("button", { name: "Expand empty" }).click();
  await emptyRead;
  assert.ok(reads.includes("/work/empty:"));
  await root.press("Space");
  await root.and(page.locator('[aria-checked="false"]:not([aria-disabled="true"])')).waitFor();
  assert.deepEqual(saves[0], {
    endpoint: "/api/preferences/source-selection",
    body: { path: "/work", kind: "directory", included: false },
  });
});

void test("mixed legacy rules and typed leaves dispatch distinct selection commands", async (t) => {
  const { page, saves } = await openPicker(t, {
    rules: { instructions: ["/work"], instructionIncludes: ["/work/a"], skills: ["/work/a"] },
  });
  const root = page.getByRole("treeitem", { name: "work", exact: true });
  assert.equal(await root.getAttribute("aria-checked"), "mixed");
  await root.press("Space");
  await root.and(page.locator('[aria-checked="true"]:not([aria-disabled="true"])')).waitFor();
  assert.deepEqual(saves[0]?.body, { path: "/work", kind: "directory", included: true });
  const instruction = page.getByRole("treeitem", { name: "CLAUDE.md, instruction" });
  const skill = page.getByRole("treeitem", { name: "CLAUDE.md, skill" });
  await instruction.press("Space");
  await instruction
    .and(page.locator('[aria-checked="false"]:not([aria-disabled="true"])'))
    .waitFor();
  await skill.press("Space");
  await skill.and(page.locator('[aria-checked="false"]:not([aria-disabled="true"])')).waitFor();
  assert.deepEqual(
    saves.slice(1).map((save) => save.body),
    [
      { path: "/work/CLAUDE.md", kind: "instructions", included: false },
      { path: "/work/CLAUDE.md", kind: "skills", included: false },
    ],
  );
});

void test("filename exclusions remain actionable and unknown rules can be removed", async (t) => {
  const { page, saves } = await openPicker(t, {
    rules: { instructions: ["/missing"], filenames: ["CLAUDE.md"] },
  });
  const instruction = page.getByRole("treeitem", { name: "CLAUDE.md, instruction" });
  assert.equal(await instruction.getAttribute("aria-disabled"), "true");
  assert.equal(await instruction.getAttribute("aria-description"), "Excluded by filename");
  await page.getByText("Ignore by filename", { exact: true }).click();
  await page.getByRole("checkbox", { name: /CLAUDE\.md/ }).uncheck();
  await instruction.and(page.locator(':not([aria-disabled="true"])')).waitFor();
  assert.deepEqual(saves[0], {
    endpoint: "/api/preferences/source-filename",
    body: { filename: "CLAUDE.md", ignored: false },
  });
  const disclosure = page.getByText("Saved path rules", { exact: true });
  await disclosure.click();
  const removal = page.waitForResponse((response) =>
    response.url().endsWith("/source-path-rule/remove"),
  );
  await page.getByRole("button", { name: "Remove instructions exclude for /missing" }).click();
  await removal;
  await page.waitForFunction(
    () => document.activeElement?.textContent?.includes("Saved path rules") === true,
  );
  assert.deepEqual(saves[1], {
    endpoint: "/api/preferences/source-path-rule/remove",
    body: { path: "/missing", kind: "instructions", rule: "exclude" },
  });
});

void test("delayed failed folder reads retry and page without stealing focus", async (t) => {
  const { page, reads, releaseBranch } = await openPicker(t, { holdBranch: true });
  const branchRead = page.waitForRequest((request) => request.url().includes("path=%2Fwork%2Fa"));
  await page.getByRole("button", { name: "Expand a" }).click();
  await branchRead;
  const root = page.getByRole("treeitem", { name: "work", exact: true });
  await root.focus();
  releaseBranch();
  const retry = page.getByRole("button", { name: "Retry loading folders" });
  await retry.waitFor();
  assert.equal(await root.evaluate((element) => element === document.activeElement), true);
  await retry.click();
  const more = page.getByRole("button", { name: "Show more folders" });
  await more.waitFor();
  await more.click();
  await page.getByRole("treeitem", { name: "later", exact: true }).waitFor();
  assert.equal(
    await page
      .getByRole("treeitem", { name: "a", exact: true })
      .evaluate((row) => row === document.activeElement),
    true,
  );
  assert.deepEqual(
    reads.filter((read) => read.startsWith("/work/a:")),
    ["/work/a:", "/work/a:", "/work/a:page-2"],
  );
});

void test("failed saves restore observed selection without replay", async (t) => {
  const { page, saves } = await openPicker(t, { failSave: true });
  const root = page.getByRole("treeitem", { name: "work", exact: true });
  await root.press("Space");
  await page.getByRole("alert").getByText("Could not confirm the save.").waitFor();
  assert.equal(await root.getAttribute("aria-checked"), "true");
  assert.equal(await root.evaluate((element) => element === document.activeElement), true);
  assert.equal(saves.length, 1);
});

void test("closing and reopening during a held save preserves pending selection", async (t) => {
  const { page, saves, releaseSave, saveStarted, sourceReads } = await openPicker(t, {
    holdSave: true,
  });
  const initialReads = sourceReads();
  const root = page.getByRole("treeitem", { name: "work", exact: true });
  await root.press("Space");
  await saveStarted;
  await root.and(page.locator('[aria-checked="false"][aria-disabled="true"]')).waitFor();
  await page.getByRole("button", { name: "Close sources" }).click();
  await page.getByRole("region", { name: "Sources" }).waitFor({ state: "detached" });
  await page.getByRole("button", { name: "Open sources" }).click();
  await root.and(page.locator('[aria-checked="false"][aria-disabled="true"]')).waitFor();
  assert.equal(saves.length, 1);
  assert.equal(sourceReads(), initialReads);
  const refreshed = page.waitForResponse((response) => response.url().endsWith("/sources"));
  releaseSave();
  await refreshed;
  await root.and(page.locator('[aria-checked="false"]:not([aria-disabled="true"])')).waitFor();
  assert.equal(saves.length, 1);
  assert.equal(sourceReads(), initialReads + 1);
});

void test("a save failing while closed remains visible after reopening", async (t) => {
  const { page, saves, releaseSave, saveStarted } = await openPicker(t, {
    holdSave: true,
    failSave: true,
  });
  const root = page.getByRole("treeitem", { name: "work", exact: true });
  await root.press("Space");
  await saveStarted;
  await page.getByRole("button", { name: "Close sources" }).click();
  await page.getByRole("region", { name: "Sources" }).waitFor({ state: "detached" });
  const response = page.waitForResponse((response) => response.url().endsWith("/source-selection"));
  releaseSave();
  await response;
  await page.getByRole("button", { name: "Open sources" }).click();
  await page.getByRole("alert").getByText("Could not confirm the save.").waitFor();
  await root.and(page.locator('[aria-checked="true"]:not([aria-disabled="true"])')).waitFor();
  assert.equal(saves.length, 1);
});
