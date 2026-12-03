import assert from "node:assert/strict";
import { test } from "node:test";
import { tailDrafts } from "../../../chat/transcript-viewport/TranscriptTailDrafts.ts";
import type { ToolDraft } from "../../../sessions/SessionEvents.ts";

function draft(
  entryId: string,
  executionId: string,
  requestId: string,
  order: number,
  state: ToolDraft["state"] = "drafted",
): ToolDraft {
  return {
    session: "session",
    boot: "boot",
    version: 1,
    executionId,
    requestId,
    callId: entryId,
    entryId,
    name: "read",
    order,
    state,
    argumentBytes: 0,
    head: "",
    tail: "",
  };
}

void test("tail drafts keep promoted calls until durable and order batches by execution and request", () => {
  const rows = tailDrafts(
    [
      draft("second", "one", "request", 2, "promoted"),
      draft("other", "two", "request", 0),
      draft("first", "one", "request", 1, "drafting"),
      draft("durable", "one", "request", 0, "promoted"),
      draft("discarded", "one", "request", 3, "discarded"),
    ],
    new Set(["durable"]),
  );
  assert.deepEqual(
    rows.map(({ draft, batchedWithPrevious, batchedWithNext }) => [
      draft.entryId,
      batchedWithPrevious,
      batchedWithNext,
    ]),
    [
      ["first", false, true],
      ["second", true, false],
      ["other", false, false],
    ],
  );
});

void test("consecutive subagent drafts share a plural heading", () => {
  const one = { ...draft("one", "execution", "request", 0), name: "subagent" };
  const two = { ...draft("two", "execution", "request", 1), name: "subagent" };
  assert.deepEqual(
    tailDrafts([one, two], new Set()).map((row) => row.subagentHeading),
    ["Subagents", null],
  );
  assert.equal(tailDrafts([one], new Set())[0]?.subagentHeading, "Subagent");
});
