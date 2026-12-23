import { readdirSync, readFileSync } from "node:fs";
import { join } from "node:path";
import { testDeclarations } from "./TestDeclarations.ts";
import { testKind } from "./TestFiles.ts";

const directoryWarningThreshold = 20;
const generated = new Set(["dist", "node_modules"]);

export function checkUi(root: string) {
  const problems: string[] = [];
  const warnings: string[] = [];
  const source = readdirSync(join(root, "src"), { withFileTypes: true });
  const features = new Set(source.filter((item) => item.isDirectory()).map((item) => item.name));

  function checkFile(file: string) {
    if (!/\.[cm]?[jt]sx?$/iu.test(file)) return;
    const kind = testKind(file);
    const underTests = file.startsWith("tests/");
    if (kind && !underTests) {
      problems.push(
        `${file}: test outside tests/. Move it under tests/<feature>/ beside its other suites.`,
      );
    } else if (
      !kind &&
      /(?:^|[./])(test|spec|cases|browser|integration|e2e)\.[cm]?[jt]sx?$/iu.test(file)
    ) {
      problems.push(
        `${file}: undiscovered test name. Use *.test.ts, *.browser.ts or *.integration.ts under tests/<feature>/.`,
      );
    }
    const text = readFileSync(join(root, file), "utf8");
    if (kind || text.includes("node:test"))
      problems.push(...testDeclarations(file, text, !!kind && underTests).problems);
  }

  function visit(folder: string) {
    const entries = readdirSync(join(root, folder), { withFileTypes: true }).filter(
      (entry) => folder || !generated.has(entry.name),
    );
    if (entries.length > directoryWarningThreshold) {
      const folders = entries.filter((entry) => entry.isDirectory()).length;
      warnings.push(
        `source/ui${folder ? `/${folder}` : ""}: ${entries.length} entries (${entries.length - folders} files, ${folders} folders). Group related behaviour only if it makes the directory easier to navigate.`,
      );
    }
    for (const entry of entries) {
      const path = folder ? `${folder}/${entry.name}` : entry.name;
      if (
        folder === "tests" &&
        entry.isDirectory() &&
        entry.name !== "support" &&
        !features.has(entry.name)
      ) {
        problems.push(
          `${path}: no matching src/${entry.name}/ feature. Put unit, browser and integration tests together under their owning feature. Group further by behaviour there.`,
        );
      }
      if (
        folder === "tests" &&
        entry.isFile() &&
        !source.some(
          (item) =>
            item.isFile() &&
            item.name.replace(/\.tsx?$/u, "") ===
              entry.name.replace(/\.(test|browser|integration)\.ts$/u, ""),
        )
      ) {
        problems.push(
          `${path}: move this file into its feature directory or put shared fixtures in tests/support/.`,
        );
      }
      if (entry.isDirectory()) visit(path);
      else checkFile(path);
    }
  }
  visit("");
  return { problems, warnings };
}

if (import.meta.main) {
  const { problems, warnings } = checkUi(process.cwd());
  for (const warning of warnings) console.warn(`UI warning: ${warning}`);
  for (const problem of problems) {
    console.error(`UI: ${problem}`);
    process.exitCode = 1;
  }
}
