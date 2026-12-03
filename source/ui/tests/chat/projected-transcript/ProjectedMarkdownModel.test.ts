import assert from "node:assert/strict";
import { test } from "node:test";
import { safeMarkdownLink } from "../../../markdown-rendering/MarkdownLinkPolicy.ts";
import { projectedMarkdownValue } from "../../../chat/projected-transcript/ProjectedMarkdownModel.ts";
import type {
  ProjectedMarkdownValue,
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

function markdown(values: readonly ProjectedMarkdownValue[]): ProjectedTranscriptMarkdown {
  return {
    id: "id",
    representationVersion: 1,
    identity: { entryId: "entry", messageId: "message", entryOrder: 0 },
    order: 0,
    kind: "markdown",
    source,
    contentStamp: "",
    geometry: { textUtf8Bytes: 0, lineBreaks: 0 },
    contexts: [],
    text: [],
    values,
  };
}

void test("inline values and absent fields differ from missing support", () => {
  const record = markdown([{ ...reference, key: null, text: "inline" }]);
  const values = new Map<string, string>();
  assert.equal(projectedMarkdownValue(values, record, 1, "destination"), "inline");
  assert.equal(projectedMarkdownValue(values, record, 2, "destination"), undefined);
  assert.equal(projectedMarkdownValue(values, record, 1, "title"), undefined);
  assert.throws(
    () => projectedMarkdownValue(values, markdown([reference]), 1, "destination"),
    /metadata was not resolved/u,
  );
});

void test("complete 1 MiB metadata reaches the renderer without changed link policy", () => {
  const fragment = "x".repeat(1024 * 1024);
  const values = new Map([
    ["hash", `https://example.test/${fragment}🦆`],
    ["title", `${fragment}🦆`],
    ["language", `${fragment}🦆`],
    ["unsafe", `javascript:${fragment}`],
  ]);
  const record = markdown([
    reference,
    { ...reference, key: "title", kind: "title" },
    { ...reference, key: "language", kind: "language" },
    { ...reference, context: 2, key: "unsafe" },
  ]);
  assert.equal(
    safeMarkdownLink(projectedMarkdownValue(values, record, 1, "destination")),
    values.get("hash"),
  );
  assert.equal(projectedMarkdownValue(values, record, 1, "title"), values.get("title"));
  assert.equal(projectedMarkdownValue(values, record, 1, "language"), values.get("language"));
  assert.equal(
    safeMarkdownLink(projectedMarkdownValue(values, record, 2, "destination")),
    undefined,
  );
});
