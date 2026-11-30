import assert from "node:assert/strict";
import test from "node:test";
import { TranscriptResourceBudget } from "../../../chat/TranscriptResourceBudget.ts";
import { Warmth } from "../../../chat/TranscriptWarmth.ts";

const drain = () => new Promise<void>((resolve) => setImmediate(resolve));

void test("visible work can evict speculation, but reuses capacity only after release settles", async () => {
  const budget = new TranscriptResourceBudget({
    retained: 1,
    concurrent: 1,
    estimatedBytes: 100,
    visibleCeiling: 1,
  });
  const calls: string[] = [];
  let failRelease!: (reason: Error) => void;
  const release = new Promise<void>((_, reject) => (failRelease = reject));
  const warm = budget.watch({
    start: async () => void calls.push("warm"),
    stop: () => {
      calls.push("release");
      return release;
    },
  });
  const visible = budget.watch({
    start: async () => void calls.push("visible"),
    stop: async () => {},
  });
  warm.update(Warmth.warm);
  await drain();
  visible.update(Warmth.visible);
  await drain();
  assert.deepEqual(calls, ["warm", "release"]);
  failRelease(new Error("Disconnected"));
  await drain();
  assert.deepEqual(calls, ["warm", "release", "visible"]);
});

void test("estimated bytes limit speculation rather than visible or selected content", async () => {
  const budget = new TranscriptResourceBudget({ retained: 8, concurrent: 2, estimatedBytes: 100 });
  const calls: string[] = [];
  const image = budget.watch({
    estimate: 200,
    start: async () => void calls.push("load"),
    stop: async () => void calls.push("release"),
  });
  image.update(Warmth.warm);
  await drain();
  assert.deepEqual(calls, []);
  image.update(Warmth.visible);
  await drain();
  image.update(Warmth.pinned);
  await drain();
  assert.deepEqual(calls, ["load"]);
  image.update(Warmth.retained);
  await drain();
  assert.deepEqual(calls, ["load", "release"]);
});
