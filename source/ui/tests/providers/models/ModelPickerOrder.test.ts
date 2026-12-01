import assert from "node:assert/strict";
import { test } from "node:test";
import type { ModelPickerOption } from "../../../providers/models/ModelOptions.ts";
import {
  olderModelKeys,
  sortModelPickerOptions,
} from "../../../providers/models/ModelPickerOrder.ts";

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

void test("only earlier releases with a corroborated same-variant lineage collapse", () => {
  const oldFlash = catalogModel("google/gemini-3.7-flash", "2026-07", "gemini");
  const flash = catalogModel(
    "google/gemini-3.8-flash",
    "2026-08",
    "gemini",
    "google/gemini-3.8-flash",
  );
  const neon = catalogModel("google/gemini-4-neon", "2026-09", "gemini");
  const pro = catalogModel("google/gemini-3.7-flash-pro", "2026-06-25", "gemini");
  const otherMaker = catalogModel("local/gemini-3.6-flash", "2026-06", "gemini");
  const otherSeries = catalogModel("google/gemini-3.6-flash", "2026-05", "gemini-legacy");
  const unmatched = model("gemini-3.5-flash", "2026-01", { modelSeries: "gemini" });
  const undated = catalogModel("google/gemini-3.4-flash", null, "gemini");
  const models = sortModelPickerOptions([
    oldFlash,
    flash,
    neon,
    pro,
    otherMaker,
    otherSeries,
    unmatched,
    undated,
  ]);
  assert.deepEqual(olderModelKeys(models, null), new Set([oldFlash.key]));
  assert.equal(olderModelKeys(models, oldFlash.key).size, 0);
  assert.equal(
    olderModelKeys(
      models.filter(({ key }) => key !== flash.key),
      null,
    ).size,
    0,
  );
});

void test("same releases do not displace each other but a newer release can displace all older provider copies", () => {
  const recent = catalogModel("openai/gpt-5.5-luna", "2026-09-30", "gpt-luna");
  const recentOnRelay = {
    ...recent,
    key: `relay/${recent.modelId}`,
    connectionId: "relay",
    releaseDate: "2026-09-28",
  };
  const sameDate = catalogModel("openai/gpt-5.4-luna", "2026-09-30", "gpt-luna");
  const overlapping = catalogModel("openai/gpt-5.3-luna", "2026-09", "gpt-luna");
  const duplicate = catalogModel("openai/gpt-5.2-luna", "2026-08-30", "gpt-luna");
  const duplicateOnAnotherProvider = {
    ...duplicate,
    key: `relay/${duplicate.modelId}`,
    connectionId: "relay",
  };
  const older = catalogModel("openai/gpt-5.1-luna", "2026-08-29", "gpt-luna");
  const models = sortModelPickerOptions([
    recent,
    recentOnRelay,
    sameDate,
    overlapping,
    duplicate,
    duplicateOnAnotherProvider,
    older,
  ]);
  assert.deepEqual(
    olderModelKeys(models, null),
    new Set([duplicate.key, duplicateOnAnotherProvider.key, older.key]),
  );
  assert.deepEqual(
    olderModelKeys(models, duplicate.key),
    new Set([duplicateOnAnotherProvider.key, older.key]),
  );
});

void test("recognized provider spellings corroborate identity without erasing size, date or variant tags", () => {
  const sonnet = catalogModel(
    "anthropic/claude-sonnet-4-6",
    "2026-11",
    "claude-sonnet",
    "claude-sonnet-4.6",
  );
  const olderSonnet = catalogModel("anthropic/claude-sonnet-4-5", "2026-10", "claude-sonnet");
  const ollama = catalogModel(
    "deepseek/deepseek-v3.2",
    "2026-09",
    "deepseek",
    "deepseek-v3.2:cloud",
  );
  const olderOllama = catalogModel(
    "deepseek/deepseek-v3.1",
    "2026-08",
    "deepseek",
    "deepseek-v3.1-cloud",
  );
  const sized = catalogModel(
    "deepseek/deepseek-v3.0",
    "2026-08",
    "deepseek",
    "deepseek-v3.0:20b-cloud",
  );
  const dated = catalogModel(
    "deepseek/deepseek-v2.9",
    "2026-07",
    "deepseek",
    "deepseek-v2.9-2026-07-02",
  );
  const variant = catalogModel(
    "deepseek/deepseek-v2.8",
    "2026-06",
    "deepseek",
    "deepseek-v2.8-fast",
  );
  const models = [sonnet, olderSonnet, ollama, olderOllama, sized, dated, variant];
  assert.deepEqual(
    olderModelKeys(sortModelPickerOptions(models), null),
    new Set([olderSonnet.key, olderOllama.key]),
  );
});

function catalogModel(
  canonicalModelId: string,
  releaseDate: string | null,
  modelSeries: string,
  id = canonicalModelId.split("/")[1]!,
) {
  return model(id, releaseDate, { modelSeries, canonicalModelId });
}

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
