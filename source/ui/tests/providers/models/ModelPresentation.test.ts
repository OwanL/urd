import assert from "node:assert/strict";
import test from "node:test";
import {
  modelDisplayName,
  uniqueModelNames,
} from "../../../src/providers/models/ModelPresentation.ts";

void test("model names only use an unambiguous catalog cache", () => {
  const options = [
    { modelId: "gpt-5-mini", modelLabel: "GPT-5 mini" },
    { modelId: "gpt-5.1", modelLabel: "GPT-5.1" },
  ];
  assert.deepEqual(
    [...uniqueModelNames(options)],
    [
      ["gpt-5-mini", "GPT-5 mini"],
      ["gpt-5.1", "GPT-5.1"],
    ],
  );
  const conflict = [
    { modelId: "shared", modelLabel: "First" },
    { modelId: "shared", modelLabel: "Second" },
  ];
  assert.deepEqual([...uniqueModelNames(conflict)], []);
  assert.deepEqual([...uniqueModelNames([])], []);
  assert.equal(modelDisplayName("gpt-5-mini", uniqueModelNames(options)), "GPT-5 mini");
  assert.equal(modelDisplayName("unknown", uniqueModelNames(options)), "unknown");
  assert.equal(modelDisplayName("gpt-5-mini", null), "gpt-5-mini");
  assert.equal(modelDisplayName("", uniqueModelNames(options)), null);
  assert.equal(modelDisplayName(null, uniqueModelNames(options)), null);
});
