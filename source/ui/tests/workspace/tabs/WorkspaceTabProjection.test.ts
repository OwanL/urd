import assert from "node:assert/strict";
import test from "node:test";
import { projectWorkspaceTabs } from "../../../src/workspace/tabs/WorkspaceTabProjection.ts";

void test("question tabs lead the unpinned strip without changing saved order", () => {
  const saved = Object.freeze([
    "pinned",
    "pinned-question",
    "ordinary",
    "first-question",
    "working",
    "last-known-question",
    "active-working",
    "opening",
  ]);
  const pinned = new Set(["pinned", "pinned-question"]);
  const statuses = {
    "first-question": "waiting",
    working: "running",
    "last-known-question": "updates-paused",
    "active-working": "running",
    opening: "running",
  };
  const questions = {
    "pinned-question": "pending",
    "first-question": "pending",
    "last-known-question": "last-known",
  } as const;
  const projected = projectWorkspaceTabs(
    saved,
    "active-working",
    pinned,
    true,
    { statuses, questionStatuses: questions },
    "opening",
  );
  assert.deepEqual(projected, {
    visibleTabs: [
      "pinned",
      "pinned-question",
      "first-question",
      "last-known-question",
      "ordinary",
      "active-working",
      "opening",
    ],
    menuTabs: [
      "pinned",
      "pinned-question",
      "first-question",
      "last-known-question",
      "ordinary",
      "working",
      "active-working",
      "opening",
    ],
    workingTabs: ["working", "active-working"],
    workingTabId: "active-working",
  });
  const restored = projectWorkspaceTabs(
    saved,
    "active-working",
    pinned,
    true,
    { statuses: { ...statuses, "first-question": "idle" }, questionStatuses: {} },
    "opening",
  );
  assert.deepEqual(
    restored.visibleTabs,
    saved.filter((id) => id !== "working"),
  );
});

void test("unknown layout keeps all tabs in their original positions", () => {
  const open = ["ordinary", "question"];
  const projected = projectWorkspaceTabs(
    open,
    "ordinary",
    new Set(),
    false,
    { statuses: {}, questionStatuses: { question: "pending" } },
    null,
  );
  assert.equal(projected.visibleTabs, open);
  assert.equal(projected.menuTabs, open);
});
