import assert from "node:assert/strict";
import test from "node:test";
import { RequestError } from "../../http/RequestError.ts";
import type {
  UserMessageReceipt,
  UserMessageSubmission,
} from "../../sessions/inputs/UserMessageSubmission.ts";
import type {
  SessionPreparation,
  SessionPreparationReceipt,
} from "../../sessions/SessionPreparation.ts";
import { NewChatDraft } from "../../workspace/NewChatDraft.ts";
import { selection, snapshot } from "./WorkspaceCommandsFixture.ts";

const settings = { workingDirectory: "/chosen", connectionIds: [] };
const model = { ...selection, reasoningEffort: "low", supportsImages: true };

function fixture() {
  let record: string | null = null;
  const storage = {
    getItem: () => record,
    setItem: (_key: string, value: string) => {
      record = value;
    },
    removeItem: () => {
      record = null;
    },
  } as unknown as Storage;
  const prepared: { id: string; body: SessionPreparation }[] = [];
  const submitted: { id: string; body: UserMessageSubmission }[] = [];
  const accepted: UserMessageReceipt[] = [];
  const uploads: string[] = [];
  const image = new Blob(["draft image"], { type: "image/png" });
  let preparation: SessionPreparationReceipt | null = null;
  let receipt: UserMessageReceipt | null = null;
  const client = {
    async prepareSession(id: string, body: SessionPreparation) {
      const persisted = new NewChatDraft(client, access).view.state;
      assert.equal(persisted.preparation?.sessionId, id);
      assert.deepEqual(persisted.preparation?.original, body);
      prepared.push({ id, body });
      preparation = { sessionId: id, status: "prepared" };
      return preparation;
    },
    async getSessionPreparation() {
      return preparation;
    },
    async submitMessage(id: string, body: UserMessageSubmission) {
      const persisted = new NewChatDraft(client, access).view.state;
      assert.equal(persisted.attempt?.phase, "submitting");
      assert.deepEqual(persisted.attempt?.original, body);
      submitted.push({ id, body });
      return accept(id, body);
    },
    async getMessageReceipt() {
      return receipt;
    },
    async getSnapshot(sessionId: string) {
      return snapshot({
        sessionId,
        historyRevision: 0,
        workingDirectory: settings.workingDirectory,
      });
    },
    async setWorkingDirectory(_id: string, path: string) {
      return path;
    },
    async getSubagentProviders() {
      return { connectionIds: [] };
    },
    async setSubagentProviders(_id: string, connectionIds: SessionPreparation["connectionIds"]) {
      return { connectionIds };
    },
  };
  const access = {
    storage: () => storage,
    changed: () => {},
    promote: (receipt: UserMessageReceipt) => {
      accepted.push(receipt);
      return true;
    },
    images: {
      read: async () => image,
      upload: async (_session: string, id: string, bytes: Blob) => {
        assert.equal(bytes, image);
        uploads.push(id);
        return { imageId: id, width: 1, height: 1 };
      },
      remove: async () => {},
    },
  };
  return {
    storage,
    client,
    prepared,
    submitted,
    accepted,
    uploads,
    draft: () => new NewChatDraft(client, access),
    setReceipt: (value: UserMessageReceipt | null) => {
      receipt = value;
    },
  };
}

function accept(sessionId: string, submission: UserMessageSubmission): UserMessageReceipt {
  return {
    sessionId,
    submission,
    acceptance: "accepted",
    refusalReason: null,
    executionId: "execution",
  };
}

void test("a lost first acknowledgement checks on reload and only repeats the exact submission on explicit Retry", async () => {
  const env = fixture();
  const originalSubmit = env.client.submitMessage;
  env.client.submitMessage = async (id, body) => {
    const accepted = await originalSubmit(id, body);
    env.setReceipt({ ...accepted, submission: { ...body, text: "different intent" } });
    throw new Error("Connection lost");
  };
  const draft = env.draft();
  draft.editText("  keep exact text  ");
  draft.addImage("original-image");
  await draft.send(model, settings);
  assert.equal(draft.editable, false);
  draft.editText("should not change");
  draft.removeImage("original-image");
  assert.equal(draft.view.state.text, "  keep exact text  ");
  assert.deepEqual(draft.view.state.imageIds, ["original-image"]);

  const restored = env.draft();
  await restored.check();
  assert.equal(restored.view.status.kind, "unknown");
  assert.equal(env.accepted.length, 0);
  assert.equal(env.prepared.length, 1);
  assert.equal(env.submitted.length, 1);
  assert.deepEqual(env.uploads, ["original-image"]);

  env.setReceipt(null);
  env.client.submitMessage = originalSubmit;
  await restored.retry();
  assert.deepEqual(env.submitted, [env.submitted[0], env.submitted[0]]);
  assert.equal(env.accepted.length, 1);
  assert.equal(restored.view.state.text, "");
  assert.deepEqual(restored.view.state.imageIds, []);
});

void test("a lost preparation acknowledgement does not dispatch a message until explicit Retry", async () => {
  const env = fixture();
  const prepare = env.client.prepareSession;
  env.client.prepareSession = async (id, body) => {
    await prepare(id, body);
    throw new Error("Connection lost before preparation acknowledgement");
  };
  const draft = env.draft();
  draft.editText("draft");
  await draft.send(model, settings);
  assert.equal(draft.view.status.kind, "unknown");
  assert.equal(env.submitted.length, 0);

  const restored = env.draft();
  await restored.check();
  assert.equal(env.prepared.length, 1);
  assert.equal(env.submitted.length, 0);
  assert.equal(restored.editable, false);

  env.client.prepareSession = prepare;
  await restored.retry();
  assert.deepEqual(env.prepared, [env.prepared[0], env.prepared[0]]);
  assert.equal(env.submitted[0]?.id, env.prepared[0]?.id);
  assert.equal(env.accepted.length, 1);
});

void test("a saved refusal unlocks the draft and the corrected Send reuses the prepared session", async () => {
  const env = fixture();
  const originalSubmit = env.client.submitMessage;
  env.client.submitMessage = async (id, body) => ({
    ...(await originalSubmit(id, body)),
    acceptance: "refused",
    refusalReason: "capacity",
    executionId: null,
  });
  const draft = env.draft();
  draft.editText("first version");
  await draft.send(model, settings);
  assert.equal(draft.view.status.kind, "refused");
  assert.equal(draft.view.state.text, "first version");
  assert.equal(draft.editable, true);
  assert.equal(env.accepted.length, 0);

  const directories: string[] = [];
  const providerChanges: SessionPreparation["connectionIds"][] = [];
  env.client.setWorkingDirectory = async (_id, path) => {
    directories.push(path);
    return path;
  };
  env.client.setSubagentProviders = async (_id, connectionIds) => {
    providerChanges.push(connectionIds);
    return { connectionIds };
  };
  env.client.submitMessage = originalSubmit;
  draft.editText("corrected version");
  const changedModel = { ...model, reasoningEffort: "medium" };
  await draft.send(changedModel, { workingDirectory: "/corrected", connectionIds: null });
  assert.equal(env.prepared.length, 1);
  assert.deepEqual(directories, ["/corrected"]);
  assert.deepEqual(providerChanges, [null]);
  assert.equal(env.submitted[0]?.id, env.submitted[1]?.id);
  assert.notEqual(env.submitted[0]?.body.submissionId, env.submitted[1]?.body.submissionId);
  assert.equal(env.accepted[0]?.submission.text, "corrected version");
  assert.deepEqual(env.accepted[0]?.submission.llmSelection, changedModel);
});

void test("an unwritable journal dispatches nothing and closed preparation keeps the draft", async () => {
  const env = fixture();
  const draft = env.draft();
  draft.editText("keep me");
  const write = env.storage.setItem;
  env.storage.setItem = () => {
    throw new Error("Storage full");
  };
  await draft.send(model, settings);
  assert.equal(env.prepared.length, 0);
  env.storage.setItem = write;
  draft.retryStorage();
  env.client.prepareSession = async () => {
    throw new RequestError(410, "Closed");
  };
  await draft.send(model, settings);
  assert.equal(draft.view.status.kind, "closed");
  assert.equal(env.submitted.length, 0);
  draft.keepDraft();
  assert.equal(draft.view.state.text, "keep me");
  assert.equal(draft.editable, true);
});
