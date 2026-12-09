import assert from "node:assert/strict";
import test from "node:test";
import { formatToolInput } from "../../../../chat/transcript/tool-calls/ToolCallInspection.ts";
import {
  bridgedDraftTitle,
  clearDraftTitle,
  rememberDraftTitle,
} from "../../../../chat/transcript/tool-calls/ToolInspectionPresentation.ts";

void test("draft title bridge is bounded and can be cleared", () => {
  rememberDraftTitle("entry-1", "Draft title", "Draft detail");
  assert.deepEqual(bridgedDraftTitle("entry-1"), { title: "Draft title", detail: "Draft detail" });
  for (let index = 0; index < 51; index++)
    rememberDraftTitle(`entry-${index + 2}`, `Title ${index}`, null);
  assert.equal(bridgedDraftTitle("entry-1"), undefined);
  assert.equal(bridgedDraftTitle("entry-52")?.title, "Title 50");
  clearDraftTitle("entry-52");
  assert.equal(bridgedDraftTitle("entry-52"), undefined);
});

void test("pretty-prints JSON input and preserves non-JSON input", () => {
  assert.equal(
    formatToolInput('{"path":"src/a.ts","line":2}'),
    '{\n  "path": "src/a.ts",\n  "line": 2\n}',
  );
  assert.equal(formatToolInput("not JSON"), "not JSON");
});
