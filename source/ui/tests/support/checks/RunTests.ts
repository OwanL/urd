import { readFileSync } from "node:fs";
import { relative, resolve } from "node:path";
import { run } from "node:test";
import { spec } from "node:test/reporters";
import { testDeclarations } from "./TestDeclarations.ts";
import { testFiles, testKinds } from "./TestFiles.ts";

const kind = testKinds.find((value) => value === process.argv[2]);
if (!kind) throw new Error(`Expected one of ${testKinds.join(", ")}`);
const withIntegration = kind === "browser" && process.argv.includes("--integration");
const kinds = withIntegration ? (["browser", "integration"] as const) : [kind];
const files = kinds.flatMap((suite) => {
  const found = testFiles(suite);
  if (!found.length)
    throw new Error(`No *.${suite}.ts files found under tests/. Restore suite discovery.`);
  return found;
});

function fail(message: string) {
  console.error(`UI: ${message}`);
  process.exitCode = 1;
}

// Compare declarations with real test events. Node reports an empty file as a
// synthetic passing test and can silently filter siblings of a focused test.
const missing = new Map<string, Set<string>>();
for (const file of files) {
  const path = relative(process.cwd(), file);
  const { sites, problems } = testDeclarations(path, readFileSync(file, "utf8"), true);
  for (const problem of problems) fail(problem);
  if (!sites.size && !problems.length)
    fail(`${path}: no cases. Register tests directly in this file with node:test.`);
  missing.set(file, sites);
}
if (process.exitCode) process.exit(process.exitCode);

// A single browser worker can also run integration cases against independent
// profiles in the same .NET process. Pass exactly the files checked above.
const results = run({
  argv: kind === "browser" ? files : [],
  files: kind === "browser" ? [resolve(import.meta.dirname, "../BrowserTests.ts")] : files,
  isolation: kind === "browser" ? "process" : "none",
});
results.on("test:fail", () => {
  process.exitCode = 1;
});
results.on("test:summary", ({ success }) => {
  if (!success) process.exitCode = 1;
});
results.on("test:pass", ({ file, name, details, skip, todo, line, column }) => {
  if (skip !== undefined || todo !== undefined) {
    fail(`${file}:${line} skipped or unfinished: ${name}. Restore the test and run it.`);
    return;
  }
  if (file && line && details.type === "test" && name !== file)
    missing.get(file)?.delete(`${line}:${column}`);
});
results.on("end", () => {
  if (process.exitCode) return;
  for (const [file, sites] of missing) {
    for (const site of sites)
      fail(
        `${relative(process.cwd(), file)}:${site}: test did not run. Check for filters, conditional registration or missing imports.`,
      );
  }
});
results.pipe(new spec()).pipe(process.stdout);
