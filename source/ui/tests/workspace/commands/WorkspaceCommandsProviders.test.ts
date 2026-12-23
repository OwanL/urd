import assert from "node:assert/strict";
import test from "node:test";
import { deferred } from "../../support/Deferred.ts";
import {
  continuableSnapshot,
  selection,
  sessionId,
  snapshot,
} from "../../support/fixtures/SessionSnapshots.ts";
import { fixture, commands, continuationReceipt, emptyClient } from "./WorkspaceCommandsFixture.ts";

void test("Queue and Continue do not dispatch while this session's provider change is pending", async () => {
  const workspace = fixture();
  const save = deferred<{ connectionIds: readonly string[] | null }>();
  const dispatched: string[] = [];
  const coordinator = commands(workspace.access, {
    ...emptyClient(),
    async enqueuePrompt(id, submission) {
      dispatched.push("queue");
      return { sessionId: id, submission, status: "queued" };
    },
    continueSession: async (_id, submission) => {
      dispatched.push("continue");
      return continuationReceipt(submission);
    },
    setSubagentProviders: () => save.promise,
  });

  const saving = coordinator.saveSubagentProviders(sessionId, []);
  await coordinator.enqueuePrompt(sessionId, snapshot(), selection);
  await coordinator.continueSession(sessionId, continuableSnapshot(), true);
  assert.deepEqual(dispatched, []);
  assert.equal(workspace.read().chats[sessionId]?.draft, "submitted text");

  save.resolve({ connectionIds: [] });
  await saving;
  await coordinator.continueSession(sessionId, continuableSnapshot(), true);
  assert.deepEqual(dispatched, ["continue"]);
});
