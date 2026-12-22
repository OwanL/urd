import assert from "node:assert/strict";
import test from "node:test";
import {
  StreamingTextPace,
  streamingFadeWidth,
} from "../../../../src/chat/transcript/streaming/StreamingTextPace.ts";

void test("a burst advances between arrivals and cannot stay masked past its deadline", () => {
  const pace = new StreamingTextPace();
  pace.append(32, 0);
  const initial = pace.remaining;
  assert.ok(initial < 32 && initial > 0);
  pace.advance(16);
  assert.ok(pace.remaining < initial && pace.remaining > 0);
  pace.append(32, 90);
  pace.advance(345);
  assert.ok(pace.remaining <= 32 - streamingFadeWidth, "the earlier burst is fully visible");
  pace.advance(435);
  assert.equal(pace.pending, false);
});

void test("an unusually large batch and an explicit flush keep the visual queue bounded", () => {
  const pace = new StreamingTextPace();
  pace.append(1000, 0);
  assert.ok(pace.remaining > 0 && pace.remaining < 100);
  pace.finish();
  assert.equal(pace.pending, false);
});
