import assert from "node:assert/strict";
import test from "node:test";
import { placePopover } from "../../controls/PopoverGeometry.ts";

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

void test("places side popovers to the right and flips left when needed", () => {
  const right = placePopover(
    { left: 100, right: 120, top: 200, bottom: 230 },
    size,
    viewport,
    "right",
  );
  assert.deepEqual(right, {
    placement: "right",
    left: 130,
    top: 200,
    maxWidth: 784,
    maxHeight: 584,
  });

  const left = placePopover(
    { left: 600, right: 620, top: 200, bottom: 230 },
    size,
    viewport,
    "right",
  );
  assert.equal(left.placement, "left");
  assert.equal(left.left, 390);
});

void test("clamps side popovers at viewport edges and handles clipped anchors", () => {
  const clamped = placePopover(
    { left: 100, right: 120, top: 570, bottom: 590 },
    size,
    viewport,
    "right",
  );
  assert.equal(clamped.placement, "right");
  assert.equal(clamped.top, 472);

  const clipped = placePopover(
    { left: 790, right: 820, top: -20, bottom: 10 },
    size,
    viewport,
    "right",
  );
  assert.equal(clipped.placement, "left");
  assert.equal(clipped.left, 580);
  assert.equal(clipped.top, 8);

  for (const [left, right, expected] of [
    [-100, -80, 8],
    [900, 920, 592],
  ] as const) {
    const offscreen = placePopover({ left, right, top: 200, bottom: 230 }, size, viewport, "right");
    assert.equal(offscreen.left, expected);
  }
});

void test("falls back vertically when neither horizontal side fits", () => {
  const fallback = placePopover(
    { left: 130, right: 150, top: 180, bottom: 200 },
    size,
    { width: 300, height: 600 },
    "right",
  );
  assert.equal(fallback.placement, "below");
  assert.equal(fallback.left, 92);
  assert.equal(fallback.top, 206);
  assert.equal(fallback.maxHeight, 386);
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
