import { basename, relative } from "node:path";
import { describe } from "node:test";
import { pathToFileURL } from "node:url";
import { testFiles } from "./checks/TestFiles.ts";
// Register shared fixture teardown on the root, not on the first suite to import it.
import "./ViteBrowserFixture.ts";
import { shareTranscriptServerProcess } from "../chat/transcript/TranscriptHost.ts";

shareTranscriptServerProcess();

// Start long serial suites first so the other workers aren't idle at the end.
const longSuites = new Set([
  "BrowserViewerGeometry.browser.ts",
  "ChatSmoke.browser.ts",
  "WorkspaceMembership.browser.ts",
]);
const files = testFiles("browser").sort(
  (a, b) =>
    Number(longSuites.has(basename(b))) - Number(longSuites.has(basename(a))) || a.localeCompare(b),
);
if (!files.length) throw new Error("No Chromium tests found");

// Run files in parallel, but keep each file's hooks and shared pages serial.
await describe("Chromium", { concurrency: 8 }, async () => {
  for (const file of files) {
    await describe(relative(process.cwd(), file), { concurrency: false }, async () => {
      await import(pathToFileURL(file).href);
    });
  }
});
