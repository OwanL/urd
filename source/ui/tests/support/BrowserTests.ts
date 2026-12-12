import { globSync } from "node:fs";
import { join } from "node:path";
import { describe } from "node:test";
import { fileURLToPath, pathToFileURL } from "node:url";
// Register shared fixture teardown on the root, not on the first suite to import it.
import "./ViteBrowserFixture.ts";
import { shareTranscriptServerProcess } from "../browser/TranscriptHost.ts";

shareTranscriptServerProcess();

const directory = fileURLToPath(new URL("../browser/", import.meta.url));
// FirstSendFixture owns a module-level server and scripted replies. The npm
// command gives each of its suites a separate Node process.
const files = globSync("*.browser.ts", {
  cwd: directory,
  exclude: ["FirstSend*.browser.ts"],
}).sort();
if (!files.length) throw new Error("No Chromium tests found");

// Run files in parallel, but keep each file's hooks and shared pages serial.
await describe("Chromium", { concurrency: 8 }, async () => {
  for (const file of files) {
    await describe(file, { concurrency: false }, async () => {
      await import(pathToFileURL(join(directory, file)).href);
    });
  }
});
