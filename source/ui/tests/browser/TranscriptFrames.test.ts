import assert from "node:assert/strict";
import test from "node:test";
import { assertStableRows } from "./TranscriptFrames.ts";

const row = (block: string, top: number, height: number) => ({
  id: block,
  block,
  text: block,
  top,
  height,
  titles: [],
});

void test("stable frames account for clipping by a moving viewport without hiding shifts or pop-ins", () => {
  const first = {
    positionVersion: "4",
    viewport: { top: 48, bottom: 584 },
    rows: [row("clipped", -100, 115), row("reading", 15, 200)],
  };
  const moved = {
    positionVersion: "4",
    viewport: { top: 69, bottom: 584 },
    rows: [row("reading", -6, 200)],
  };
  const committed = { ...moved, positionVersion: "6" };
  assert.doesNotThrow(() => assertStableRows([first, moved, committed], 6));
  assert.throws(() =>
    assertStableRows([first, { ...moved, rows: [row("reading", -3, 200)] }, committed], 6),
  );
  assert.throws(() =>
    assertStableRows([first, { ...moved, rows: [row("other", -6, 200)] }, committed], 6),
  );
  assert.throws(() =>
    assertStableRows([first, { ...moved, viewport: null, rows: [] }, committed], 6),
  );
});
