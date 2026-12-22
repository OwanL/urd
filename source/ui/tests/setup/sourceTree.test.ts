import assert from "node:assert/strict";
import test from "node:test";
import type { SourceIgnoreRules } from "../../src/preferences/PreferencesClient.ts";
import {
  applySourceChange,
  filenameKey,
  isWithin,
  pathKey,
  sourceChecks,
  sourceTargetId,
  unknownSourceRules,
} from "../../src/setup/sourceRules.ts";
import {
  buildSourceCatalog,
  externalSourcesId,
  projectSourceTree,
} from "../../src/setup/sourceTree.ts";

const emptyRules: SourceIgnoreRules = {
  instructions: [],
  skills: [],
  instructionIncludes: [],
  skillIncludes: [],
  filenames: [],
};
const directory = (path: string) => ({ kind: "directory" as const, path });
const preview = (paths: string[]) => ({
  paths,
  eligibleCount: 0,
  estimatedTokens: 0,
  partial: false,
});

void test("merges inferred and listed folders, showing empty folders and both typed leaves", () => {
  const catalog = buildSourceCatalog({
    workingDirectory: "/repo",
    instructions: preview(["/repo/a/nested/AGENTS.md", "/repo/a/SKILL.md"]),
    skills: preview(["/repo/a/SKILL.md", "/packaged/reader/SKILL.md"]),
  });
  const a = sourceTargetId(directory("/repo/a"));
  const tree = projectSourceTree(
    catalog,
    new Map([
      [
        catalog.rootId,
        {
          directories: [
            { name: "a", path: "/repo/a" },
            { name: "empty", path: "/repo/empty" },
          ],
        },
      ],
    ]),
    new Set([catalog.rootId, a, externalSourcesId, "external:/packaged/reader"]),
    sourceChecks(emptyRules, []),
  );
  assert.deepEqual(
    tree.nodes[0]?.children?.map(({ name }) => name),
    ["a", "empty"],
  );
  assert.deepEqual(
    tree.nodes[0]?.children?.[0]?.children?.map(
      ({ name, accessibleLabel }) => accessibleLabel ?? name,
    ),
    ["nested", "SKILL.md, instruction", "SKILL.md, skill"],
  );
  assert.equal(tree.nodes[1]?.children?.[0]?.children?.[0]?.accessibleLabel, "SKILL.md, skill");
  assert.deepEqual([...tree.reachable.values()], ["/repo", "/repo/a"]);
});

void test("inherits across Windows separators and roots without matching sibling prefixes", () => {
  assert.equal(isWithin("C:\\REPO\\src\\AGENTS.md", "c:/repo/SRC"), true);
  assert.equal(isWithin("C:\\repo\\AGENTS.md", "c:\\"), true);
  assert.equal(isWithin("\\\\server\\share\\dir\\AGENTS.md", "\\\\SERVER\\SHARE\\"), true);
  assert.equal(isWithin("/repo/AGENTS.md", "/"), true);
  assert.equal(isWithin("/repo/ab/file", "/repo/a"), false);
  assert.notEqual(pathKey("/repo/a\\b"), pathKey("/repo/a/b"));
});

void test("a POSIX directory with a literal backslash stays distinct from a nested path", () => {
  const path = "/repo/with\\backslash";
  const nested = "/repo/with/backslash";
  const catalog = buildSourceCatalog({
    workingDirectory: "/repo",
    instructions: preview([`${path}/AGENTS.md`, `${nested}/AGENTS.md`]),
    skills: preview([]),
  });
  const parentId = sourceTargetId(directory("/repo/with"));
  const literalId = sourceTargetId(directory(path));
  const rules = applySourceChange(emptyRules, { ...directory(path), included: false });
  const dirs = new Map([[catalog.rootId, { directories: [{ name: "with\\backslash", path }] }]]);
  const tree = projectSourceTree(
    catalog,
    dirs,
    new Set([catalog.rootId, parentId]),
    sourceChecks(rules, []),
  );
  const children = tree.nodes[0]?.children;
  assert.equal(children?.find(({ id }) => id === literalId)?.check?.state, false);
  assert.equal(children?.find(({ id }) => id === literalId)?.name, "with\\backslash");
  assert.equal(children?.find(({ id }) => id === parentId)?.children?.[0]?.check?.state, true);
});

void test("shared folder selection changes policy for both kinds, including future files", () => {
  const legacy = { ...emptyRules, instructions: ["/repo/a"] };
  const folder = directory("/repo/a");
  const before = sourceChecks(legacy, []);
  assert.equal(before.check(folder), "mixed");
  const both = applySourceChange(legacy, before.toggle(folder)!);
  assert.deepEqual(both, emptyRules);
  const excluded = applySourceChange(both, sourceChecks(both, []).toggle(folder)!);
  for (const kind of ["instructions", "skills"] as const) {
    assert.equal(sourceChecks(excluded, []).check({ kind, path: "/repo/a/new/file.md" }), false);
    assert.equal(sourceChecks(excluded, []).check({ kind, path: "/repo/ab/new/file.md" }), true);
  }
});

void test("typed leaves and nested folder includes create category-local or shared exceptions", () => {
  const rule = { ...emptyRules, instructions: ["/repo"], skills: ["/repo"] };
  const path = "/repo/a/AGENTS.md";
  const instruction = { kind: "instructions" as const, path };
  const toggled = applySourceChange(rule, { ...instruction, included: true });
  const first = sourceChecks(toggled, []);
  assert.equal(first.check(directory("/repo")), "mixed");
  assert.equal(first.check(directory("/repo/a")), "mixed");
  assert.equal(first.check(instruction), true);
  assert.equal(first.check({ kind: "skills", path }), false);
  const folder = directory("/repo/a");
  const second = applySourceChange(toggled, first.toggle(folder)!);
  assert.deepEqual(second, {
    ...rule,
    instructionIncludes: [folder.path],
    skillIncludes: [folder.path],
  });
  assert.equal(sourceChecks(second, []).check(folder), true);
  assert.deepEqual(applySourceChange(second, { ...folder, included: false }), rule);
});

void test("filename exclusions never imply excluding future sources or block skills", () => {
  assert.equal(filenameKey("agent-instructions.md"), filenameKey("AGENT_INSTRUCTIONS.md"));
  assert.notEqual(pathKey("/repo/agent-instructions.md"), pathKey("/repo/AGENT_INSTRUCTIONS.md"));
  const path = "/repo/agent-instructions.md";
  const rules = { ...emptyRules, filenames: ["AGENT_INSTRUCTIONS.md"] };
  const folder = directory("/repo");
  const checks = sourceChecks(rules, [path]);
  assert.equal(checks.check(folder), "mixed");
  assert.deepEqual(checks.toggle(folder), { ...folder, included: false });
  assert.equal(checks.toggle({ kind: "instructions", path }), null);
  assert.equal(checks.check({ kind: "skills", path }), true);
  assert.deepEqual(
    applySourceChange(rules, { filename: "agent-instructions.md", ignored: false }),
    emptyRules,
  );
});

void test("unknown path rules stay distinct and can be removed without altering descendants", () => {
  const rules = {
    ...emptyRules,
    instructions: ["/repo", "/elsewhere"],
    instructionIncludes: ["/repo/unknown"],
    skills: ["/repo/unknown/deeper"],
  };
  const [include, exclude] = unknownSourceRules(
    rules,
    new Set([
      sourceTargetId(directory("/repo")),
      sourceTargetId({ kind: "instructions", path: "/elsewhere" }),
    ]),
  );
  assert.deepEqual(include, { kind: "instructions", rule: "include", path: "/repo/unknown" });
  assert.deepEqual(exclude, { kind: "skills", rule: "exclude", path: "/repo/unknown/deeper" });
  assert.equal(sourceChecks(rules, []).check(directory("/repo")), "mixed");
  const changed = applySourceChange(rules, { ...directory("/repo/sibling"), included: false });
  assert.deepEqual(changed.instructionIncludes, rules.instructionIncludes);
  assert.deepEqual(applySourceChange(rules, include!), { ...rules, instructionIncludes: [] });
});
