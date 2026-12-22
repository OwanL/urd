import { readdirSync } from "node:fs";
import { join, resolve } from "node:path";

export const testKinds = ["test", "browser", "integration"] as const;
export type TestKind = (typeof testKinds)[number];

export function testKind(file: string) {
  return testKinds.find((kind) => file.endsWith(`.${kind}.ts`));
}

export function testFiles(kind: TestKind) {
  const root = resolve(import.meta.dirname, "../..");
  return readdirSync(root, { recursive: true, withFileTypes: true })
    .filter((entry) => entry.isFile() && testKind(entry.name) === kind)
    .map((entry) => join(entry.parentPath, entry.name))
    .sort();
}
