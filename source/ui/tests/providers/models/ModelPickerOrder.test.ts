import assert from "node:assert/strict";
import { test } from "node:test";
import type { ModelPickerOption } from "../../../providers/models/ModelOptions.ts";
import { sortModelPickerOptions } from "../../../providers/models/ModelPickerOrder.ts";

void test("orders globally by release date ahead of price, without guessing from model versions", () => {
  const expected = [
    model("claude-sonnet-4-6", "2026-12", { outputPrice: null }),
    model("gpt-5.2", "2026-11-29"),
    model("gpt-5.3", "2026-10-01", { outputPrice: 200 }),
    model("gpt-5.4", "2026-02-30", { outputPrice: 150 }),
    model("gpt-5.1", "2026-13", { outputPrice: 100 }),
    model("gpt-5.10"),
    model("gpt-5.11", "2026-11-01T12:00:00Z", { outputPrice: null }),
  ];
  assert.deepEqual(sortModelPickerOptions(expected.toReversed()), expected);
});

void test("ties use reference output price and then stable provider/model identity", () => {
  const expected = [
    model("zeta", "2026-12-01", { outputPrice: 12 }),
    model("alpha", "2026-12-01", { outputPrice: 0 }),
    model("beta", "2026-12-01", { outputPrice: 0 }),
    model("zeta", "2026-12-01", { outputPrice: Infinity, connectionId: "another" }),
    model("zeta", "2026-12-01", { outputPrice: null, connectionId: "main" }),
  ];
  assert.deepEqual(sortModelPickerOptions(expected.toReversed()), expected);
});

function model(
  id: string,
  releaseDate: string | null = null,
  overrides: Partial<ModelPickerOption> = {},
): ModelPickerOption {
  return {
    key: `${overrides.connectionId ?? "main"}/${id}`,
    connectionId: "main",
    modelId: id,
    modelLabel: id,
    providerLabel: "Provider",
    inputPrice: 0,
    outputPrice: 1,
    priceSource: null,
    priceCapturedAt: null,
    supportsImages: false,
    releaseDate,
    ...overrides,
  };
}
