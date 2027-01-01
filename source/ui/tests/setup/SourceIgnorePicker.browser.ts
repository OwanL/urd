import assert from "node:assert/strict";
import test from "node:test";
import { fixtureWithApi } from "../support/BrowserFixtureServer.ts";
import { viteBrowserFixture } from "../support/ViteBrowserFixture.ts";

const fixture = viteBrowserFixture("SourceIgnorePickerFixture");
const getPage = fixture.serialPage();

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
  rule?: string;
  filename?: string;
  ignored?: boolean;
};

async function openPicker(
  t: import("node:test").TestContext,
  options: {
    rules?: Partial<Rules>;
    holdBranch?: boolean;
  } = {},
) {
  const page = await getPage();
  const held: (() => void)[] = [];
  t.after(() => {
    for (const release of held) release();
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
  let branchAttempts = 0;
  const listing = (paths: string[]) => ({
    paths,
    eligibleCount: paths.length,
    estimatedTokens: 100,
    partial: false,
  });
  const address = await fixtureWithApi(t, fixture.path, (url, request, response) => {
    const json = (value: unknown, status = 200) => {
      response.writeHead(status, { "Content-Type": "application/json" }).end(JSON.stringify(value));
    };
    if (url.pathname === "/api/preferences/sources") {
      json({
        workingDirectory: "/work",
        rules,
        instructions: listing(["/work/a/AGENTS.md", "/work/CLAUDE.md"]),
        skills: listing(["/work/a/SKILL.md", "/work/CLAUDE.md"]),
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
      ["/api/preferences/source-filename", "/api/preferences/source-path-rule/remove"].includes(
        url.pathname,
      )
    ) {
      const command = JSON.parse(request.body) as Command;
      saves.push({ endpoint: url.pathname, body: command });
      if (url.pathname.endsWith("source-filename")) {
        rules.filenames = command.ignored
          ? [...rules.filenames, command.filename!]
          : rules.filenames.filter((name) => name !== command.filename);
      } else {
        const key =
          command.rule === "include"
            ? command.kind === "instructions"
              ? "instructionIncludes"
              : "skillIncludes"
            : (command.kind as "instructions" | "skills");
        rules[key] = rules[key].filter((path) => path !== command.path);
      }
      json({ sourceIgnores: rules });
    } else response.destroy();
  });
  await page.goto(address);
  await page.getByRole("region", { name: "Sources" }).waitFor();
  return {
    page,
    saves,
    reads,
    releaseBranch: () => held.shift()?.(),
  };
}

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
