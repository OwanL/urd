import assert from "node:assert/strict";
import test from "node:test";
import {
  addBucketModel,
  areModelBucketsConfigured,
  describeBucket,
  modelBuckets,
  removeBucketModel,
  setBucketModelEffort,
} from "../../src/preferences/ModelBucketSelection.ts";

const first = { connectionId: "provider-a", modelId: "vendor/shared" };
const second = { connectionId: "provider-b", modelId: "vendor/shared" };
const another = { connectionId: "provider-a", modelId: "vendor/another" };

void test("adding a bucket member deduplicates pairs, not bare model IDs", () => {
  assert.deepEqual(addBucketModel([first, another], { ...first }), [first, another]);
  assert.deepEqual(addBucketModel([first, another], second), [first, another, second]);
});

void test("removing a bucket member leaves other pairs and returns an empty bucket", () => {
  assert.deepEqual(removeBucketModel([first, second, another], { ...first }), [second, another]);
  assert.deepEqual(removeBucketModel([first], { ...first }), []);
});

void test("setting a bucket entry's effort replaces only that pair and skips redundant saves", () => {
  assert.deepEqual(setBucketModelEffort([first, second], first, "low"), [
    { ...first, reasoningEffort: "low" as const },
    second,
  ]);
  assert.deepEqual(setBucketModelEffort([first, second], second, "extraHigh"), [
    first,
    { ...second, reasoningEffort: "extraHigh" as const },
  ]);
  const withEffort = [{ ...first, reasoningEffort: "medium" as const }];
  assert.equal(setBucketModelEffort(withEffort, first, "medium"), withEffort);
});

void test("setup requires preferences and a model in every bucket", () => {
  assert.deepEqual(modelBuckets, ["small", "medium", "large"]);
  assert.equal(areModelBucketsConfigured(undefined), false);
  assert.equal(areModelBucketsConfigured(null), false);
  for (const emptyBucket of modelBuckets) {
    const choices = { small: [first], medium: [second], large: [another] };
    choices[emptyBucket] = [];
    assert.equal(areModelBucketsConfigured(choices), false, `${emptyBucket} is empty`);
  }
  assert.equal(
    areModelBucketsConfigured({ small: [first], medium: [second], large: [another] }),
    true,
  );
});

void test("describes empty and populated buckets", () => {
  assert.equal(describeBucket([]), "Empty");
  assert.equal(describeBucket([first]), "1 model");
});
