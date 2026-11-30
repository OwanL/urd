import assert from "node:assert/strict";
import test from "node:test";
import { RequestError } from "../../../../http/RequestError.ts";
import { checkRetainedRows } from "../../../../chat/transcript/viewport/TranscriptRetainedRows.ts";
import type { PositionedRow } from "../../../../chat/transcript/viewport/TranscriptRows.ts";
import type { TranscriptPositionWindow } from "../../../../sessions/transcript/Messages.ts";

function row(id: string): PositionedRow {
  return {
    descriptor: {
      entry: { executionId: "e", entryId: id, kind: "text", historyRevision: 1 },
      createdAt: null,
      text: null,
      tool: null,
    },
    rank: 0,
    toolLabel: null,
    subagent: undefined,
  };
}

const present = row("present").descriptor;
const window: TranscriptPositionWindow = {
  state: { sessionId: "s", historyRevision: 1, positionVersion: 2, entryCount: 1, totalWeight: 1 },
  entries: [
    { descriptor: present, position: { ...present.entry, rank: 0, weight: 1, prefixWeight: 0 } },
  ],
  target: null,
  toolLabels: {},
  hasBefore: false,
  hasAfter: false,
  settlements: [],
};

void test("structural refresh checks offscreen retained rows and drops only confirmed missing rows", async () => {
  const checked: string[] = [];
  const removed: string[] = [];
  const client = {
    getEntryPosition: async (_session: string, entry: PositionedRow["descriptor"]["entry"]) => {
      checked.push(entry.entryId);
      if (entry.entryId === "missing") throw new RequestError(404, null);
      if (entry.entryId === "failed") throw new RequestError(503, null);
      return window;
    },
  };
  await checkRetainedRows(
    client,
    "s",
    window,
    [row("present"), row("missing"), row("missing"), row("survives"), row("failed")],
    new AbortController().signal,
    (key) => removed.push(key),
  );
  assert.deepEqual(checked, ["missing", "survives", "failed"]);
  assert.deepEqual(removed, ["e/missing/text/1"]);
});

void test("aborted position checks cannot remove retained rows", async () => {
  const controller = new AbortController();
  const removed: string[] = [];
  const client = {
    getEntryPosition: async () => {
      controller.abort();
      throw new RequestError(404, null);
    },
  };
  await checkRetainedRows(client, "s", window, [row("missing")], controller.signal, (key) =>
    removed.push(key),
  );
  assert.deepEqual(removed, []);
});
