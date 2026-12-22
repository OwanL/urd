import { globSync } from "node:fs";
import { basename, join } from "node:path";
import { describe } from "node:test";
import { fileURLToPath, pathToFileURL } from "node:url";
// Register shared fixture teardown on the root, not on the first suite to import it.
import "./ViteBrowserFixture.ts";
import { shareTranscriptServerProcess } from "../chat/transcript/TranscriptHost.ts";

shareTranscriptServerProcess();

const directory = fileURLToPath(new URL("../", import.meta.url));
// Start long serial suites first so the other workers aren't idle at the end.
const longSuites = new Set([
  "BrowserViewerGeometry.browser.ts",
  "ChatSmoke.browser.ts",
  "WorkspaceMembership.browser.ts",
]);
const files = globSync("**/*.browser.ts", { cwd: directory }).sort(
  (a, b) =>
    Number(longSuites.has(basename(b))) - Number(longSuites.has(basename(a))) || a.localeCompare(b),
);
if (!files.length) throw new Error("No Chromium tests found");

// Run files in parallel, but keep each file's hooks and shared pages serial.
await describe("Chromium", { concurrency: 8 }, async () => {
  for (const file of files) {
    await describe(file, { concurrency: false }, async () => {
      await import(pathToFileURL(join(directory, file)).href);
    });
  }
});
