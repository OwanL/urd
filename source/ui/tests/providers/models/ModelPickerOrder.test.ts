import assert from "node:assert/strict";
import { test } from "node:test";
import type { ModelPickerOption } from "../../../providers/models/ModelPicker.tsx";
import { sortModelPickerOptions } from "../../../providers/models/ModelPickerOrder.ts";

void test("the flat list mixes model families in descending output-price order", () => {
  const labels = [
    "Fabel 5.2",
    "Astra6.2",
    "Opus 5.5",
    "Sol 6.2",
    "Terra 6.1",
    "Luna 6",
    "Fabel 5.1",
    "Opus 5",
    "Fabel 5",
    "Sol 6",
    "Terra 5.6",
    "Luna 5.6",
  ];
  const models = labels.map((label, index) => ({
    ...model(label, 100 - index),
    inputPrice: index,
  }));
  assert.deepEqual(
    sortModelPickerOptions(models.toReversed()).map(({ modelLabel }) => modelLabel),
    labels,
  );
});

void test("all newer provider variants precede older siblings without moving the family as a block", () => {
  const oldest = model("Claude Fable 5", 100, "Anthropic", "claude-fable-5");
  const older = model("Claude Fable 5.1", 70, "Anthropic", "claude-fable-5-1");
  const newest = model("Claude Fable 5.2", 40, "Anthropic", "claude-fable-5-2");
  const relay = model("Fable 5.2", 2, "Relay", "anthropic/claude-fable-5.2");
  const astra = model("Astra 6.2", 80, "OpenAI", "gpt-6.2-astra");
  const opus = model("Opus 5.5", 20, "Anthropic", "claude-opus-5-5");
  const sol = model("Sol 6", 1, "OpenAI", "gpt-6-sol");
  const input = [oldest, relay, astra, sol, older, opus, newest];
  const expected = [astra, newest, opus, relay, older, oldest, sol];
  assert.deepEqual(sortModelPickerOptions(input), expected);
  assert.deepEqual(sortModelPickerOptions(input.toReversed()), expected);
});

void test("family associations require ID evidence and matching variants and generations", () => {
  const bare = model("Astra 6.1", 100, "Other", "astra-6.1");
  const branded = model("GPT Astra 6.2", 1, "OpenAI", "gpt-6.2-astra");
  assert.deepEqual(sortModelPickerOptions([branded, bare]), [bare, branded]);

  const older = model("Claude Fable 5.1", 100, "Anthropic", "claude-fable-5-1");
  const newer = model("Fable 5.2", 1, "Relay", "anthropic/claude-fable-5.2");
  assert.deepEqual(sortModelPickerOptions([older, newer]), [newer, older]);

  const mismatchedVariant = model("Fable 5.2", 1, "Relay", "claude-fable-5.2-pro");
  const mismatchedVersion = model("Fable 5.2", 2, "Relay", "claude-fable-5.1");
  assert.deepEqual(sortModelPickerOptions([mismatchedVariant, mismatchedVersion, older]), [
    older,
    mismatchedVersion,
    mismatchedVariant,
  ]);
});

void test("ties break by provider, model name, model ID and connection regardless of input order", () => {
  const models = [
    model("Zeta", 1, "A provider", "a", "another"),
    model("Zeta", 1, "A provider", "a", "main"),
    model("Zeta", 1, "A provider", "b", "earlier"),
    model("Zeta Long", 1, "A provider", "a", "before"),
    model("Alpha", 1, "B provider", "a", "last"),
  ];
  assert.deepEqual(sortModelPickerOptions(models.toReversed()), models);
});

void test("free is a real price; unavailable prices rank last unless they block an older generation", () => {
  const priced = model("Paid", 1);
  const free = model("Free", 0);
  const unavailable = [
    model("A Missing", null),
    model("B Infinite", Infinity),
    model("C Invalid", NaN),
    model("D Negative", -2),
  ];
  const newer = model("Grok 4.6", null);
  const older = model("Grok 4.5", 20);
  assert.deepEqual(sortModelPickerOptions([older, newer, free, ...unavailable, priced]), [
    priced,
    free,
    ...unavailable,
    newer,
    older,
  ]);
});

void test("generation inference handles compact names and numerical minors but not dates or variant names", () => {
  const codex = model("GPT-5.2 Codex", 60, "OpenAI", "gpt-5.2-codex");
  const earlierSnapshot = model("September snapshot", 50, "OpenAI", "gpt-5.2-20260920");
  const laterSnapshot = model("October snapshot", 35, "OpenAI", "gpt-5.2-2026-10-31");
  const gpt = model("GPT 5.10", 2, "OpenAI", "openai/gpt-5.10");
  const olderSonnet = model("Claude Sonnet4.6", 30, "Anthropic", "older-sonnet");
  const newerSonnet = model("Claude4.10Sonnet", 1, "Relay", "newer-sonnet");
  const ambiguous = model("Claude Sonnet 4.6", 10, "Other", "claude-sonnet-4-5");
  assert.deepEqual(
    sortModelPickerOptions([
      laterSnapshot,
      olderSonnet,
      codex,
      newerSonnet,
      earlierSnapshot,
      ambiguous,
      gpt,
    ]),
    [codex, ambiguous, gpt, earlierSnapshot, laterSnapshot, newerSonnet, olderSonnet],
  );
});

function model(
  modelLabel: string,
  outputPrice: number | null,
  providerLabel = "Provider",
  modelId = modelLabel,
  connectionId = providerLabel,
): ModelPickerOption {
  return {
    key: `${connectionId}/${modelId}`,
    connectionId,
    modelId,
    modelLabel,
    providerLabel,
    inputPrice: 0,
    outputPrice,
    priceSource: null,
    priceCapturedAt: null,
    supportsImages: false,
  };
}
