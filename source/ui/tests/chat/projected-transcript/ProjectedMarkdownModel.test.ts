import assert from "node:assert/strict";
import { test } from "node:test";
import {
  projectedMarkdownValue,
  projectedMarkdownValues,
} from "../../../chat/projected-transcript/ProjectedMarkdownModel.ts";
import type {
  ProjectedMarkdownValue,
  ProjectedTranscriptBlock,
  ProjectedTranscriptMarkdown,
} from "../../../sessions/transcript/ProjectedTranscriptProtocol.ts";

const source = { start: 10, end: 20 };
const reference: ProjectedMarkdownValue = {
  context: 1,
  kind: "destination",
  text: "",
  source,
  key: "hash",
};
function markdown(
  values: readonly ProjectedMarkdownValue[],
  kind: "markdown" | "value" = "markdown",
): ProjectedTranscriptMarkdown {
  return {
    id: "id",
    representationVersion: 1,
    identity: { entryId: "entry", messageId: "message", entryOrder: 0 },
    order: 0,
    kind,
    source,
    contentStamp: "",
    geometry: { textUtf8Bytes: 0, lineBreaks: 0 },
    contexts: [],
    text: [],
    values,
  };
}
function block(record: ProjectedTranscriptMarkdown): ProjectedTranscriptBlock {
  return {
    id: record.id,
    entryOrder: 0,
    kind: record.kind === "value" ? "markdownValue" : "markdown",
    markdown: record,
  };
}
function fragment(part: number, text: string, continued: boolean): ProjectedMarkdownValue {
  return { ...reference, context: 0, part, text, continued };
}

void test("inline values and missing context or kind", () => {
  const record = markdown([{ ...reference, key: null, text: "inline" }]);
  const values = projectedMarkdownValues([]);
  assert.equal(projectedMarkdownValue(values, record, 1, "destination"), "inline");
  assert.equal(projectedMarkdownValue(values, record, 2, "destination"), undefined);
  assert.equal(projectedMarkdownValue(values, record, 1, "title"), undefined);
});

void test("assembles unordered fragments across blocks and tolerates duplicates", () => {
  const record = markdown([reference]);
  const first = block(markdown([fragment(0, "abc", true)], "value"));
  const second = block(markdown([fragment(1, "def", false)], "value"));
  assert.equal(
    projectedMarkdownValue(
      projectedMarkdownValues([second, first, first]),
      record,
      1,
      "destination",
    ),
    "abcdef",
  );
});

void test("incomplete and conflicting fragments do not resolve", () => {
  const record = markdown([reference]);
  for (const fragments of [
    [fragment(0, "a", true)],
    [fragment(1, "b", false)],
    [fragment(0, "a", false), fragment(1, "b", false)],
    [fragment(0, "a", true), fragment(0, "x", true), fragment(1, "b", false)],
  ]) {
    assert.equal(
      projectedMarkdownValue(
        projectedMarkdownValues([block(markdown(fragments, "value"))]),
        record,
        1,
        "destination",
      ),
      undefined,
    );
  }
});

void test("same hash is scoped by owner, kind, identity and representation", () => {
  const record = markdown([reference]);
  const good = markdown([fragment(0, "good", false)], "value");
  const others = [
    { ...good, identity: { ...good.identity, entryId: "other" } },
    { ...good, identity: { ...good.identity, messageId: "other" } },
    { ...good, representationVersion: 2 },
    { ...good, values: [{ ...fragment(0, "bad", false), source: { start: 11, end: 20 } }] },
    { ...good, values: [{ ...fragment(0, "bad", false), kind: "title" as const }] },
  ];
  assert.equal(
    projectedMarkdownValue(
      projectedMarkdownValues([block(good), ...others.map(block)]),
      record,
      1,
      "destination",
    ),
    "good",
  );
  assert.equal(
    projectedMarkdownValue(projectedMarkdownValues(others.map(block)), record, 1, "destination"),
    undefined,
  );
});
