import assert from "node:assert/strict";
import { test } from "node:test";
import { safeMarkdownLink } from "../../../../src/markdown-rendering/MarkdownLinkPolicy.ts";
import { transcriptMarkdownValue } from "../../../../src/chat/transcript/markdown/TranscriptMarkdownModel.ts";
import type {
  TranscriptMarkdown,
  TranscriptMarkdownValue,
} from "../../../../src/sessions/transcript/TranscriptProtocol.ts";

const source = { start: 10, end: 20 };
function markdown(values: readonly TranscriptMarkdownValue[]): TranscriptMarkdown {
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

void test("inline values preserve empty and large fields and link policy", () => {
  const large = `https://example.test/${"x".repeat(1024 * 1024)}🦆`;
  const record = markdown([
    { context: 1, kind: "destination", text: large, source },
    { context: 1, kind: "title", text: "", source },
    { context: 2, kind: "destination", text: "javascript:alert(1)", source },
  ]);
  assert.equal(safeMarkdownLink(transcriptMarkdownValue(record, 1, "destination")), large);
  assert.equal(transcriptMarkdownValue(record, 1, "title"), "");
  assert.equal(transcriptMarkdownValue(record, 1, "language"), undefined);
  assert.equal(safeMarkdownLink(transcriptMarkdownValue(record, 2, "destination")), undefined);
});
