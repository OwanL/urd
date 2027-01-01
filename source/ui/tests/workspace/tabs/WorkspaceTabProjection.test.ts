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
  const knownStatuses = {
    "first-question": "waiting",
    working: "running",
    "last-known-question": "waiting",
    "active-working": "running",
    opening: "running",
  };
  const questions = {
    "pinned-question": "pending",
    "first-question": "pending",
    "last-known-question": "last-known",
  } as const;
  const activity = { observedSessions: new Set(saved), knownStatuses, questionStatuses: questions };
  const projected = projectWorkspaceTabs(
    saved,
    "active-working",
    pinned,
    true,
    activity,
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
    {
      ...activity,
      knownStatuses: { ...knownStatuses, "first-question": "idle", "last-known-question": "idle" },
      questionStatuses: {},
    },
    "opening",
  );
  assert.deepEqual(
    restored.visibleTabs,
    saved.filter((id) => id !== "working"),
  );
});

void test("the sessions list puts work last without changing the strip or saved order", () => {
  const open = Object.freeze([
    "pinned-work",
    "pinned",
    "running",
    "idle",
    "question",
    "active",
    "beyond-cap",
  ]);
  const result = projectWorkspaceTabs(
    open,
    "active",
    new Set(["pinned-work", "pinned"]),
    true,
    {
      observedSessions: new Set(open.slice(0, -1)),
      knownStatuses: {
        "beyond-cap": "running",
        "pinned-work": "compacting",
        running: "running",
        question: "waiting",
        active: "waiting",
      },
      questionStatuses: { question: "pending" },
    },
    null,
  );
  assert.deepEqual(result.menuTabs, [
    "pinned",
    "question",
    "idle",
    "beyond-cap",
    "pinned-work",
    "running",
    "active",
  ]);
  assert.deepEqual(result.visibleTabs, [
    "pinned-work",
    "pinned",
    "question",
    "idle",
    "active",
    "beyond-cap",
  ]);
  assert.deepEqual(result.workingTabs, ["running", "active"]);
});

void test("unknown layout keeps all tabs in their original positions", () => {
  const open = ["ordinary", "question"];
  const projected = projectWorkspaceTabs(
    open,
    "ordinary",
    new Set(),
    false,
    {
      observedSessions: new Set(open),
      knownStatuses: {},
      questionStatuses: { question: "pending" },
    },
    null,
  );
  assert.equal(projected.visibleTabs, open);
  assert.equal(projected.menuTabs, open);
});
