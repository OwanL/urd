import assert from "node:assert/strict";
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { dirname, join } from "node:path";
import test, { type TestContext } from "node:test";
import { checkUi } from "./CheckUi.ts";
import { testDeclarations } from "./TestDeclarations.ts";

function project(t: TestContext) {
  const root = mkdtempSync(join(tmpdir(), "urd-ui-checks-"));
  t.after(() => rmSync(root, { force: true, recursive: true }));
  mkdirSync(join(root, "src/chat"), { recursive: true });
  return {
    check: () => checkUi(root),
    put(path: string, content = "") {
      mkdirSync(dirname(join(root, path)), { recursive: true });
      writeFileSync(join(root, path), content);
    },
  };
}

void test("more than 20 immediate entries warn without failing the check", (t) => {
  const ui = project(t);
  ui.put("node_modules/module/ignored.spec.js");
  ui.put("dist/ignored.test.ts");
  ui.put("src/chat/composer/action.ts");
  for (let i = 1; i <= 19; i++) {
    ui.put(`config-${i}`);
    ui.put(`src/chat/part-${i}.ts`);
  }
  assert.deepEqual(ui.check(), { problems: [], warnings: [] });
  ui.put(".config");
  ui.put("src/chat/transcript/row.ts");
  const { problems, warnings } = ui.check();
  assert.deepEqual(problems, []);
  assert.equal(warnings.length, 2);
  assert.match(warnings[0]!, /source\/ui: 21 entries/);
  assert.match(warnings[1]!, /chat: 21 entries \(19 files, 2 folders\)/);
});

const example = `import { test as check } from "node:test";
void check("test.only in a string", () => verify({skip: false}));`;

void test("test-only behaviour groups are fine; parallel test-type trees and undiscovered tests are not", (t) => {
  const ui = project(t);
  ui.put("tests/chat/keyboard/Enter.browser.ts", example);
  ui.put("tests/chat/Enter.integration.ts", example);
  ui.put("tests/chat/Enter.test.ts", example);
  assert.deepEqual(ui.check().problems, []);
  ui.put("tests/browser/chat/Enter.browser.ts", example);
  ui.put("src/chat/Hidden.test.ts");
  ui.put("tests/chat/NotRegistered.ts", example);
  ui.put("tests/chat/Old.cases.ts");
  ui.put("tests/chat/Submit.e2e.ts", 'it("submits", exercise);');
  const errors = ui.check().problems.join("\n");
  assert.match(errors, /tests\/browser: no matching/);
  assert.match(errors, /Hidden.test.ts: test outside/);
  assert.match(errors, /NotRegistered.ts:2:6: Undiscovered/);
  assert.match(errors, /Old.cases.ts: undiscovered/);
  assert.match(errors, /Submit.e2e.ts: undiscovered/);
});

void test("reject disabled and empty Node tests, including aliases and subtests", () => {
  for (const call of [
    'check.only("one", exercise)',
    'check.describe.only("group", exercise)',
    'check["todo"]("two")',
    'check("three", {skip: true}, exercise)',
    'check("four", ctx => ctx.runOnly(true))',
    'check("five", ctx => ctx.test("child", {only: true}, exercise))',
    'check("six", async () => { /* later */ })',
    'check("seven")',
    'check("eight", () => { return undefined; })',
  ]) {
    const errors = testDeclarations("Example.test.ts", `${example}\nvoid ${call};`, true).problems;
    assert.equal(errors.length, 1, call);
    assert.match(errors[0]!, /Example.test.ts:3:/);
  }
});

void test("a passing test cannot account for a second registration on the same line", () => {
  const code = `import test from "node:test";\ntest("one", t => t.test("child", exercise)); test("two", exercise);`;
  const { sites } = testDeclarations("Example.test.ts", code, true);
  assert.deepEqual([...sites], ["2:1", "2:20", "2:46"]);
});

void test("named empty callbacks and options must not hide placeholders or focus", () => {
  const code = `${example}
    const options = {only: true};
    function noOp() {}
    const empty = () => { return; };
    check("empty", noOp);
    check("also empty", empty);
    check("focused", options, exercise);`;
  const errors = testDeclarations("Example.test.ts", code, true).problems;
  assert.equal(errors.length, 3);
  assert.match(errors[2]!, /only/);
});
