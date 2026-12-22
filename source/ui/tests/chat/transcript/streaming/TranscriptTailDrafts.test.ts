import assert from "node:assert/strict";
import { test } from "node:test";
import {
  samePendingDrafts,
  tailDrafts,
} from "../../../../src/chat/transcript/streaming/TranscriptTailDrafts.ts";
import type { ToolDraft } from "../../../../src/sessions/SessionEvents.ts";
import type { TranscriptEntryDescriptor } from "../../../../src/sessions/transcript/Messages.ts";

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
  const durable: TranscriptEntryDescriptor = {
    entry: { entryId: "durable", executionId: "one", historyRevision: 0, kind: "tool" },
    createdAt: null,
    text: null,
    tool: {
      requestId: "request",
      callId: "durable",
      name: "read",
      started: false,
      interrupted: false,
      background: false,
      batchedWithPrevious: false,
      batchedWithNext: false,
      outcome: null,
      isClosed: false,
      startedAt: null,
      endedAt: null,
    },
  };
  const first = draft("first", "one", "request", 1, "drafting");
  const promotion = draft("durable", "one", "request", 0, "promoted");
  const rows = [{ entry: durable }];
  assert.equal(samePendingDrafts([first, promotion], [first], rows), true);
  assert.equal(samePendingDrafts([first], [{ ...first, state: "drafted" }], rows), false);
  assert.equal(samePendingDrafts([first], [first, promotion], []), false);

  const { pending, continuesFrom } = tailDrafts(
    [
      draft("second", "one", "request", 2, "promoted"),
      draft("other", "two", "request", 0),
      first,
      promotion,
      draft("discarded", "one", "request", 3, "discarded"),
    ],
    [durable],
  );
  assert.equal(continuesFrom, "durable");
  assert.deepEqual(
    pending.map(({ draft, batchedWithPrevious, batchedWithNext }) => [
      draft.entryId,
      batchedWithPrevious,
      batchedWithNext,
    ]),
    [
      ["first", true, true],
      ["second", true, false],
      ["other", false, false],
    ],
  );
});

void test("consecutive subagent drafts keep separate rows in the same batch", () => {
  const one = { ...draft("one", "execution", "request", 0), name: "subagent" };
  const two = { ...draft("two", "execution", "request", 1), name: "subagent" };
  assert.deepEqual(tailDrafts([two, one], []).pending, [
    { draft: one, batchedWithPrevious: false, batchedWithNext: true },
    { draft: two, batchedWithPrevious: true, batchedWithNext: false },
  ]);
});
