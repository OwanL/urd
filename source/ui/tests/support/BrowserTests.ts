import { basename, relative } from "node:path";
import { describe } from "node:test";
import { pathToFileURL } from "node:url";
import { testFiles } from "./checks/TestFiles.ts";
// Register shared fixture teardown on the root, not on the first suite to import it.
import "./ViteBrowserFixture.ts";
import { shareTestServers } from "./TestServers.ts";

shareTestServers();

// Start long suites first so the other workers aren't idle at the end.
const longSuites = new Set([
  "BrowserViewerGeometry.browser.ts",
  "ChatSmoke.browser.ts",
  "TranscriptHistory.browser.ts",
  "WorkspaceMembership.browser.ts",
]);
const requested = process.argv.slice(2);
const files = (requested.length ? requested : testFiles("browser")).sort(
  (a, b) =>
    Number(longSuites.has(basename(b))) - Number(longSuites.has(basename(a))) || a.localeCompare(b),
);
if (!files.length) throw new Error("No Chromium tests found");

// These cases own separate browser contexts and either use independent hosts
// or read a settled transcript through independent watches.
const independentCases = new Set([
  "TabMotion.browser.ts",
  "TranscriptHistory.browser.ts",
  "WorkspaceInitialNavigation.browser.ts",
  "WorkspaceMembership.browser.ts",
]);
await describe("Browser and server fixtures", { concurrency: 6 }, async () => {
  for (const file of files) {
    const concurrency = independentCases.has(basename(file)) ? 2 : false;
    await describe(relative(process.cwd(), file), { concurrency }, async () => {
      await import(pathToFileURL(file).href);
    });
  }
});
