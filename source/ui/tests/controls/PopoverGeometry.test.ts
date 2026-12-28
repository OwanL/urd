import assert from "node:assert/strict";
import test from "node:test";
import { placePopover } from "../../src/controls/PopoverGeometry.ts";

const viewport = { width: 800, height: 600 };
const size = { width: 200, height: 120 };

void test("keeps preferred placement and aligns to the anchor", () => {
  const anchor = { left: 100, top: 200, bottom: 230 };
  assert.deepEqual(placePopover(anchor, size, viewport), {
    placement: "below",
    left: 100,
    top: 236,
    maxWidth: 784,
    maxHeight: 356,
  });
  assert.equal(placePopover(anchor, size, viewport, "above").top, 74);
});

void test("flips only when the preferred side does not fit and the other side is larger", () => {
  const anchor = { left: 100, top: 530, bottom: 560 };
  assert.equal(placePopover(anchor, size, viewport).placement, "above");
  const tall = placePopover(anchor, { width: 200, height: 900 }, viewport);
  assert.equal(tall.placement, "above");
  assert.equal(tall.maxHeight, 516);
  assert.equal(tall.top, 8);
});

void test("clamps horizontal overflow and oversized content", () => {
  assert.equal(placePopover({ left: 790, top: 30, bottom: 60 }, size, viewport).left, 592);
  assert.equal(placePopover({ left: -30, top: 30, bottom: 60 }, size, viewport).left, 8);
  const wide = placePopover(
    { left: 30, top: 30, bottom: 60 },
    { width: 900, height: 20 },
    viewport,
  );
  assert.equal(wide.left, 8);
  assert.equal(wide.maxWidth, 784);
});

void test("centers folder dialogs using the full viewport rather than space beside the anchor", () => {
  const anchor = { left: 20, top: 210, bottom: 230 };
  assert.deepEqual(
    placePopover(anchor, { width: 560, height: 560 }, { width: 600, height: 400 }, "center"),
    { placement: "center", left: 20, top: 8, maxWidth: 584, maxHeight: 384 },
  );
  const centered = placePopover(anchor, size, viewport, "center");
  assert.equal(centered.left, 300);
  assert.equal(centered.top, 240);
});

void test("handles offscreen anchors and tiny viewports without negative available sizes", () => {
  const above = placePopover({ left: 900, top: 900, bottom: 930 }, size, viewport);
  assert.equal(above.placement, "above");
  assert.equal(above.top, 472);
  assert.equal(above.maxHeight, 584);
  const tiny = placePopover({ left: 0, top: 0, bottom: 20 }, size, { width: 10, height: 10 });
  assert.equal(tiny.maxWidth, 0);
  assert.equal(tiny.maxHeight, 0);
  assert.equal(tiny.left, 5);
  assert.equal(tiny.top, 5);
});

void test("aligns the bottom-left corner of a diagonal popover to the row's top-right", () => {
  const anchor = { left: 100, right: 300, top: 300, bottom: 330 };
  assert.deepEqual(placePopover(anchor, size, viewport, "diagonal"), {
    placement: "above",
    diagonalSide: "right",
    left: 300,
    top: 180,
    maxWidth: 784,
    maxHeight: 584,
  });
});

void test("mirrors diagonal placement to the left when the right side does not fit", () => {
  const anchor = { left: 560, right: 760, top: 300, bottom: 330 };
  const result = placePopover(anchor, size, viewport, "diagonal");
  assert.equal(result.placement, "above");
  assert.equal(result.left, 360);
  assert.equal(result.diagonalSide, "left");
  assert.equal(result.top + size.height, anchor.top);
  assert.equal(result.left + size.width, anchor.left);
});

void test("diagonal placement stays beside the row at the top edge and handles offscreen anchors", () => {
  const wideAnchor = { left: 100, right: 700, top: 300, bottom: 330 };
  const above = placePopover(wideAnchor, { width: 500, height: 120 }, viewport, "diagonal");
  assert.equal(above.placement, "above");
  assert.equal(above.left, 100);
  assert.equal(above.diagonalSide, undefined);
  const beside = placePopover(
    { left: 100, right: 300, top: 50, bottom: 80 },
    size,
    viewport,
    "diagonal",
  );
  assert.equal(beside.diagonalSide, "right");
  assert.equal(beside.top, 8);
  assert.ok(beside.maxHeight >= size.height);
  const offscreen = placePopover(
    { left: 100, right: 300, top: 900, bottom: 930 },
    size,
    viewport,
    "diagonal",
  );
  assert.equal(offscreen.top, 472);
});

void test("aligns above to the anchor's end and puts detail beside or in place of its summary", () => {
  const anchor = { left: 240, right: 460, top: 300, bottom: 360 };
  assert.equal(placePopover(anchor, size, viewport, "above-end").left, 260);
  assert.equal(placePopover({ ...anchor, right: 900 }, size, viewport, "above-end").left, 592);
  const beside = placePopover(anchor, size, viewport, "beside");
  assert.equal(beside.placement, "right");
  assert.equal(beside.left, 468);
  assert.equal(beside.top, anchor.top);
  assert.equal(placePopover(anchor, size, { width: 500, height: 600 }, "beside").left, 32);
  const narrow = placePopover(
    { ...anchor, left: 100, right: 320 },
    size,
    { width: 350, height: 400 },
    "beside",
  );
  assert.equal(narrow.placement, "overlap");
  assert.equal(narrow.left, 100);
  assert.equal(narrow.top, 272);
});
