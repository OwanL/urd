import assert from "node:assert/strict";
import test from "node:test";
import { formatToolInput } from "../../../../../src/chat/transcript/tool-calls/inspection/ToolCallInspection.ts";

void test("pretty-prints JSON input and preserves non-JSON input", () => {
  assert.equal(
    formatToolInput('{"path":"src/a.ts","line":2}'),
    '{\n  "path": "src/a.ts",\n  "line": 2\n}',
  );
  assert.equal(formatToolInput("not JSON"), "not JSON");
});
