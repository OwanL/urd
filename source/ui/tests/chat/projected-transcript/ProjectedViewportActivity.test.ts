import assert from "node:assert/strict";
import { test } from "node:test";
import { ProjectedViewportActivity } from "../../../chat/projected-transcript/ProjectedViewportActivity.ts";

void test("measured viewport hosts activate resources without remounting or extra notifications", () => {
  const viewport = new ProjectedViewportActivity();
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

  viewport.setRoot(null);
  unsubscribe();
  viewport.setRoot(stagedHost);
  assert.deepEqual(observed, [null, stagedHost, null]);
});
