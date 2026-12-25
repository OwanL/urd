import assert from "node:assert/strict";
import { test } from "node:test";
import {
  anchorIndex,
  destinationFor,
  growBlocks,
  incompleteViewport,
  mountedEditorOrder,
  reusableBlockRange,
  shareUnchangedBlocks,
  viewportCoverage,
  viewportSlice,
  type TranscriptItem,
} from "../../../../src/chat/transcript/viewport/TranscriptLayout.ts";
import { utf8Index } from "../../../../src/chat/transcript/viewport/SourceGeometry.ts";
import type { TranscriptWindow } from "../../../../src/sessions/transcript/TranscriptProtocol.ts";

const entry = {
  entryId: "entry",
  executionId: "execution",
  kind: "text",
  historyRevision: 1,
} as const;
const row = {
  entryOrder: 20,
  entry: { entry, text: null, tool: null, createdAt: null },
  child: null,
  toolLabel: null,
  fold: null,
  managedImages: [],
};

function item(start: number, end: number, work = 0): TranscriptItem {
  const identity = { entryId: entry.entryId, messageId: "message", entryOrder: row.entryOrder };
  const id = `block-${start}`;
  return {
    row,
    first: start === 0,
    last: false,
    block: {
      id,
      contentStamp: id,
      entryOrder: row.entryOrder,
      kind: "markdown",
      markdown: {
        id,
        representationVersion: 2,
        identity,
        order: start,
        kind: "markdown",
        contentStamp: id,
        source: { start, end },
        geometry: { lineBreaks: 0, textUtf8Bytes: end - start },
        contexts: [],
        values: [],
        text: Array.from({ length: work }, () => ({
          context: 1,
          kind: "text",
          text: "x",
          source: { start, end },
        })),
      },
    },
  };
}

function windowFor(items: readonly TranscriptItem[]): TranscriptWindow {
  return {
    state: {
      sessionId: "session",
      historyRevision: 1,
      positionVersion: 1,
      entryCount: 40,
      totalWeight: 1000,
    },
    formatterVersion: 2,
    blocks: items.map(({ block }) => block),
    rows: [row],
    hasBefore: true,
    hasAfter: false,
    anchor: null,
    beforeCursor: null,
    afterCursor: null,
  };
}

void test("an entry match without the requested UTF-8 span is not anchor coverage", () => {
  const items = [item(64, 100), item(100, 128)];
  const anchor = { kind: "anchor", entry, utf8Offset: 100 } as const;
  assert.equal(anchorIndex(items, { ...anchor, utf8Offset: 22 }), -1);
  assert.equal(anchorIndex(items, { ...anchor, utf8Offset: 134 }), -1);
  assert.equal(anchorIndex(items, anchor), 1);
  assert.equal(anchorIndex(items, { ...anchor, before: true }), 0);
});

void test("an append to the tail watch preserves a detached reader inside the window", () => {
  const items = [item(64, 100), item(100, 128)];
  const window = windowFor(items);
  const anchor = { kind: "anchor", entry, utf8Offset: 80 } as const;
  const destination = destinationFor(
    items,
    window,
    { kind: "tail" },
    {
      target: anchor,
      followsLatest: false,
      viewportOffset: -18,
    },
    false,
  );
  assert.deepEqual(destination, { anchor, index: 0, offset: -18, tail: false });
  const follow = destinationFor(
    items,
    window,
    { kind: "tail" },
    {
      target: null,
      followsLatest: true,
      viewportOffset: 0,
    },
    false,
  );
  assert.deepEqual(follow, { anchor: null, index: 1, offset: 0, tail: true });
});

void test("a retracted reading point falls back to the canonical anchor without its old offset", () => {
  const items = [item(64, 100), item(100, 128)];
  const anchor = { kind: "anchor", entry, utf8Offset: 115 } as const;
  const destination = destinationFor(
    items,
    { ...windowFor(items), anchor },
    { kind: "tail" },
    {
      target: { ...anchor, utf8Offset: 150 },
      followsLatest: false,
      viewportOffset: -18,
    },
    false,
  );
  assert.deepEqual(destination, { anchor, index: 1, offset: 0, tail: false });
});

void test("an explicit fractional seek starts at the returned source rather than the old reading point", () => {
  const items = [item(64, 100), item(100, 128)];
  const anchor = { kind: "anchor", entry, utf8Offset: 115 } as const;
  const window = { ...windowFor(items), anchor };
  const destination = destinationFor(
    items,
    window,
    { kind: "fraction", fraction: 0.5 },
    {
      target: { ...anchor, utf8Offset: 80 },
      followsLatest: false,
      viewportOffset: -18,
    },
    true,
  );
  assert.deepEqual(destination, { anchor, index: 1, offset: 0, tail: false });
  const fromTail = destinationFor(
    items,
    window,
    { kind: "fraction", fraction: 0.5 },
    { target: null, followsLatest: true, viewportOffset: 0 },
    true,
  );
  assert.deepEqual(fromTail, destination);
});

void test("staging grows from the viewport only and advances by one indivisible large block", () => {
  const items = [item(0, 100), item(100, 128, 256), item(128, 150), item(150, 200)];
  const first = { start: 2, end: 3 };
  assert.equal(incompleteViewport(first, items.length, 100, 160, 200, false), "after");
  assert.deepEqual(growBlocks(items, first, "after", 100), { start: 2, end: 4 });
  assert.equal(incompleteViewport(first, items.length, 0, 160, 200, true), "before");
  assert.deepEqual(growBlocks(items, first, "before", 100), { start: 1, end: 3 });
  assert.equal(incompleteViewport(first, items.length, 0, 225, 200, true), null);
});

void test("the first cold growth uses measured row density without pacing from pane mount", () => {
  assert.deepEqual(viewportSlice(96, null, 190, 300, 6), { work: 96, blocks: 4 });
  assert.deepEqual(viewportSlice(96, 16, 70, 120, 3), { work: 48, blocks: 2 });
});

void test("viewport slices yield after slow work and stop growing at measured coverage", () => {
  assert.deepEqual(viewportSlice(96, 16, 120, 80, 4), { work: 48, blocks: 6 });
  assert.deepEqual(viewportSlice(96, 4, 20, 120, 3), { work: 144, blocks: 1 });
  assert.deepEqual(viewportSlice(32, 40, 800, 0, 0), { work: 24, blocks: 1 });
});

void test("viewport coverage does not count clipped-window padding as visible history", () => {
  const tail = {
    range: { start: 0, end: 3 },
    count: 3,
    point: 0,
    contentHeight: 112,
    viewportHeight: 100,
    tail: true,
    hasBefore: true,
    hasAfter: false,
    paddingTop: 16,
    paddingBottom: 28,
  };
  assert.deepEqual(viewportCoverage({ ...tail, range: { start: 1, end: 3 } }), {
    need: "before",
    adjacent: null,
    deficit: 4,
  });
  assert.equal(viewportCoverage(tail).adjacent, "before");
  assert.equal(viewportCoverage({ ...tail, hasBefore: false }).adjacent, null);
  const anchor = {
    ...tail,
    range: { start: 0, end: 2 },
    point: 10,
    tail: false,
    hasBefore: false,
    hasAfter: true,
  };
  assert.equal(viewportCoverage(anchor).need, "after");
  assert.equal(viewportCoverage({ ...anchor, range: tail.range }).adjacent, "after");
});

void test("a missing canonical destination is not the first mounted block", () => {
  const items = [item(64, 100)];
  const anchor = { kind: "anchor", entry, utf8Offset: 32 } as const;
  const window = { ...windowFor(items), anchor };
  const position = { target: null, followsLatest: false, viewportOffset: 0 };
  assert.equal(destinationFor(items, window, anchor, position, true).index, -1);
});

void test("a mounted continuation can host its matching editor", () => {
  const target = { ...entry, kind: "user" } as const;
  const userRow = { ...row, entry: { ...row.entry, entry: target } };
  const initial = { ...item(0, 100), row: userRow };
  const continuation = { ...item(100, 200), row: userRow };
  assert.equal(mountedEditorOrder([initial, continuation], target), row.entryOrder);
  assert.equal(mountedEditorOrder([continuation], target), row.entryOrder);
  assert.equal(
    mountedEditorOrder([initial, continuation], { ...target, historyRevision: 2 }),
    undefined,
  );
});

void test("UTF-8 offsets round down to Unicode scalar boundaries for DOM ranges", () => {
  const text = "a🦆é近b";
  assert.deepEqual(
    [0, 1, 2, 5, 6, 7, 8, 10, 11].map((byte) => utf8Index(text, byte)),
    [0, 1, 1, 3, 3, 4, 4, 5, 6],
  );
});

void test("sliding windows must agree on every overlapping block and its row", () => {
  const blocks = [item(0, 24), item(24, 48), item(48, 72), item(72, 96)];
  const older = blocks.slice(0, 3);
  const newer = blocks.slice(1);
  assert.ok(shareUnchangedBlocks(older, newer));
  assert.ok(shareUnchangedBlocks(newer, older));
  assert.ok(shareUnchangedBlocks(blocks, blocks.slice(1, 3)));
  assert.ok(!shareUnchangedBlocks(older, blocks.slice(3)));
  assert.ok(!shareUnchangedBlocks(older, []));

  const changed = newer[1]!;
  newer[1] = { ...changed, block: { ...changed.block, contentStamp: "edited" } };
  assert.ok(!shareUnchangedBlocks(older, newer));
  newer[1] = { ...changed, last: true };
  assert.ok(shareUnchangedBlocks(older, newer), "measured pages can reveal a clipped row end");
  assert.equal(reusableBlockRange(older, { start: 1, end: 3 }, newer), null);
  const updated = {
    ...row,
    managedImages: [{ key: "updated", width: 2, height: 2, byteLength: 64 }],
  };
  const revised = blocks.slice(1).map((block) => ({ ...block, row: updated }));
  assert.ok(!shareUnchangedBlocks(older, revised));
});

void test("an offscreen version keeps the mounted slice, but changed visible content must stage", () => {
  const items = [item(0, 24), item(24, 48), item(48, 72)];
  const range = { start: 1, end: 2 };
  const next = [item(24, 48), item(48, 72), item(72, 96)];
  assert.deepEqual(reusableBlockRange(items, range, next), { start: 0, end: 1 });
  const changed = next[0]!;
  next[0] = {
    ...changed,
    block: { ...changed.block, contentStamp: "edited" },
  };
  assert.equal(reusableBlockRange(items, range, next), null);
});
