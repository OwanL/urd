import assert from "node:assert/strict";
import test from "node:test";
import {
  submissionPreview,
  submissionTextError,
} from "../../../src/sessions/inputs/UserMessageSubmission.ts";

void test("submission previews preserve plain text and include image-only messages", () => {
  assert.equal(submissionPreview({ text: "  one\ntwo  " }), "  one\ntwo  ");
  assert.equal(submissionPreview({ text: "", imageIds: ["a"] }), "1 image");
  assert.equal(submissionPreview({ text: "Compare", imageIds: ["a", "b"] }), "Compare\n2 images");
});

void test("text validation accepts large submissions and rejects incomplete Unicode without trimming", () => {
  assert.equal(submissionTextError("  \r\n雪 🦉  "), null);
  assert.equal(submissionTextError("🦉".repeat(4096)), null);
  assert.equal(submissionTextError("🦉".repeat(4096) + " "), null);
  for (const text of ["\ud800", "\udfff", "x\ud800y", "\udfff🦉"])
    assert.match(submissionTextError(text) ?? "", /Unicode/);
});
