import assert from "node:assert/strict";
import { test } from "node:test";
import { ViewportActivity } from "../../../../src/chat/transcript/viewport/ViewportActivity.ts";

void test("measured viewport hosts activate resources without remounting or extra notifications", () => {
  const viewport = new ViewportActivity();
  const stagedHost = {} as HTMLDivElement;
  const observed: (HTMLElement | null)[] = [];
  const unsubscribe = viewport.subscribe((root) => observed.push(root));

  viewport.attach(stagedHost);
  assert.equal(viewport.node, stagedHost);
  assert.deepEqual(observed, [null]);

  viewport.setRoot(stagedHost);
  viewport.setRoot(stagedHost);
  assert.deepEqual(observed, [null, stagedHost]);
  assert.equal(viewport.node, stagedHost);
  const retained = viewport.imageBlobs!;
  const blob = new Blob(["image"]);
  retained.remember("visible", blob);

  viewport.setRoot(null);
  assert.equal(retained.read("visible"), undefined);
  retained.remember("late decode", blob);
  assert.equal(retained.read("late decode"), undefined);
  unsubscribe();
  viewport.setRoot(stagedHost);
  assert.notEqual(viewport.imageBlobs, retained);
  assert.deepEqual(observed, [null, stagedHost, null]);
});

void test("encoded image reuse is bounded by bytes and evicts least recently used entries", () => {
  const viewport = new ViewportActivity();
  viewport.setRoot({} as HTMLElement);
  const blobs = viewport.imageBlobs!;
  const image = new Blob([new Uint8Array(5 * 1024 * 1024)]);
  blobs.remember("first", image);
  blobs.remember("second", image);
  assert.equal(blobs.read("first"), image);
  blobs.remember("third", image);
  assert.equal(blobs.read("second"), undefined);
  assert.equal(blobs.read("first"), image);
  assert.equal(blobs.read("third"), image);
});
