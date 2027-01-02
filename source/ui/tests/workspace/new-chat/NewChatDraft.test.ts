import assert from "node:assert/strict";
import test from "node:test";
import { RequestError } from "../../../src/http/RequestError.ts";
import type {
  UserMessageReceipt,
  UserMessageSubmission,
} from "../../../src/sessions/inputs/UserMessageSubmission.ts";
import type {
  SessionPreparation,
  SessionPreparationReceipt,
} from "../../../src/sessions/SessionPreparation.ts";
import { NewChatDraft } from "../../../src/workspace/new-chat/NewChatDraft.ts";
import { emptyNewChat, type NewChatState } from "../../../src/workspace/new-chat/NewChatState.ts";
import { deferred } from "../../support/Deferred.ts";
import { selection, snapshot } from "../../support/fixtures/SessionSnapshots.ts";

const settings = { workingDirectory: "/chosen", connectionIds: [] };
const model = { ...selection, reasoningEffort: "low", supportsImages: true };

function fixture(saved?: NewChatState, { preparedOnHost = saved?.preparation?.confirmed } = {}) {
  let record = saved ? JSON.stringify(saved) : null;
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
  const reads: string[][] = [];
  const uploads: string[] = [];
  const closed: string[] = [];
  const image = new Blob(["draft image"], { type: "image/png" });
  let preparation: SessionPreparationReceipt | null =
    preparedOnHost && saved?.preparation
      ? { sessionId: saved.preparation.sessionId, status: "prepared" }
      : null;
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
    async closeSession(id: string) {
      closed.push(id);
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
    async getMessageReceipt(id: string, submissionId: string) {
      reads.push([id, submissionId]);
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
    async getSubagentProviders(): Promise<Pick<SessionPreparation, "connectionIds">> {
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
    reads,
    accepted,
    uploads,
    closed,
    images: access.images,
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

function savedSend(
  phase: "preparing" | "submitting",
  connectionIds: SessionPreparation["connectionIds"],
) {
  const original = {
    submissionId: "send",
    text: "hello",
    expectedHistoryRevision: 0,
    llmSelection: model,
  };
  return {
    ...emptyNewChat(),
    text: original.text,
    connectionIds,
    preparation: { sessionId: "chat", original: settings, confirmed: true },
    attempt: { original, settings: { ...settings, connectionIds }, phase, textVersion: 0 },
  };
}

void test("an editable provider list is deduplicated before first Send freezes it", async () => {
  const env = fixture({ ...emptyNewChat(), text: "draft", connectionIds: ["B", "A", "B"] });
  const draft = env.draft();
  assert.deepEqual(draft.view.state.connectionIds, ["B", "A"]);
  await draft.send(model, { ...settings, connectionIds: ["B", "A", "B"] });
  assert.deepEqual(env.prepared[0]?.body.connectionIds, ["B", "A"]);
  assert.equal(env.accepted.length, 1);
});

void test("a duplicate frozen provider list never dispatches with an extra provider", async () => {
  const saved = savedSend("preparing", ["A", "A"]);
  const env = fixture(saved);
  env.client.getSubagentProviders = async () => ({ connectionIds: ["A", "B"] });
  const draft = env.draft();
  await draft.check();
  assert.deepEqual(draft.view.state.attempt, saved.attempt);
  await draft.retry();
  assert.equal(env.submitted.length, 0);
  assert.equal(env.prepared.length, 0);
  assert.equal(draft.editable, true);
  assert.equal(draft.view.state.text, "hello");
  assert.deepEqual(draft.view.state.connectionIds, ["A"]);
  assert.match(draft.view.status.message ?? "", /providers/i);
});

void test("a malformed attempt cannot fall back to Automatic when the editable choice was inherited", async () => {
  const saved: NewChatState = savedSend("preparing", ["A", "A"]);
  delete saved.connectionIds;
  const env = fixture(saved);
  const draft = env.draft();
  await draft.retry();
  assert.equal(env.submitted.length, 0);
  assert.equal(draft.editable, true);
  assert.deepEqual(env.draft().view.state.connectionIds, ["A"]);
});

for (const confirmed of [true, false]) {
  void test(`a damaged PUT does not abandon a prepared chat (locally confirmed: ${confirmed})`, async () => {
    const saved = savedSend("preparing", ["A"]);
    const original = { ...settings, connectionIds: ["A", "A"] };
    const preparation = { ...saved.preparation, original, confirmed };
    const inherited: NewChatState = { ...saved, preparation };
    delete inherited.connectionIds;
    const env = fixture(inherited, { preparedOnHost: true });
    const draft = env.draft();
    await draft.retry();
    assert.equal(env.submitted.length, 0);
    assert.equal(draft.editable, true);
    const restored = env.draft();
    assert.deepEqual(restored.view.state.preparation, { ...preparation, confirmed: true });
    assert.deepEqual(restored.view.state.connectionIds, ["A"]);

    const writes: SessionPreparation["connectionIds"][] = [];
    env.client.getSubagentProviders = async () => ({ connectionIds: ["A", "B"] });
    env.client.setSubagentProviders = async (_id, ids) => {
      writes.push(ids);
      return { connectionIds: ids };
    };
    await restored.send(model, {
      ...settings,
      connectionIds: restored.view.state.connectionIds ?? null,
    });
    assert.deepEqual(writes, [["A"]]);
    assert.deepEqual(env.closed, []);
    assert.deepEqual(env.prepared, []);
    assert.equal(env.accepted[0]?.sessionId, preparation.sessionId);
  });
}

void test("a fresh Send checks for a prepared chat after an interrupted damaged PUT", async () => {
  const saved = savedSend("preparing", ["A", "A"]);
  const preparation = { ...saved.preparation, original: saved.attempt.settings, confirmed: false };
  const env = fixture({ ...saved, preparation, attempt: null }, { preparedOnHost: true });
  await env.draft().send(model, { ...settings, connectionIds: ["A"] });
  assert.equal(env.accepted[0]?.sessionId, preparation.sessionId);
  assert.deepEqual(env.prepared, []);
});

void test("Check must save a recovered preparation before a damaged draft can unlock", async () => {
  const saved = savedSend("preparing", ["A", "A"]);
  const original = saved.attempt.settings;
  const preparation = { ...saved.preparation, original, confirmed: false };
  const env = fixture({ ...saved, preparation }, { preparedOnHost: true });
  const draft = env.draft();
  const write = env.storage.setItem;
  env.storage.setItem = () => {
    throw new Error("Storage full");
  };
  await draft.check();
  assert.ok(draft.view.storageIssue);
  assert.equal(draft.editable, false);
  assert.deepEqual(env.draft().view.state.preparation, preparation);
  env.storage.setItem = write;
  draft.retryStorage();
  await draft.check();
  assert.deepEqual(env.draft().view.state.preparation, { ...preparation, confirmed: true });
  assert.deepEqual(draft.view.state.attempt, saved.attempt);

  env.client.getSessionPreparation = async () => null;
  await draft.retry();
  assert.equal(draft.view.status.kind, "unknown");
  draft.keepDraft();
  assert.equal(draft.editable, false);
  assert.deepEqual(env.prepared, []);
  assert.deepEqual(env.submitted, []);
});

void test("an unconfirmed malformed preparation is kept until Keep draft and never replayed", async () => {
  const saved = savedSend("preparing", ["A"]);
  const original = { ...settings, connectionIds: ["A", "A"] };
  const env = fixture({
    ...saved,
    preparation: { ...saved.preparation, original, confirmed: false },
  });
  const draft = env.draft();
  await draft.retry();
  assert.equal(draft.view.status.kind, "invalid");
  assert.deepEqual(env.draft().view.state.preparation?.original, original);
  assert.deepEqual(draft.view.state.attempt, saved.attempt);
  assert.equal(env.prepared.length, 0);
  assert.equal(env.submitted.length, 0);
  draft.keepDraft();
  assert.equal(draft.editable, true);
  assert.equal(draft.view.state.text, "hello");
  assert.equal(draft.view.state.preparation, null);
});

void test("invalid provider readback blocks dispatch until a valid read", async () => {
  const env = fixture(savedSend("preparing", ["A", "B"]));
  env.client.getSubagentProviders = async () => ({ connectionIds: ["A", "A"] });
  const draft = env.draft();
  await draft.retry();
  assert.equal(env.submitted.length, 0);
  assert.equal(draft.view.status.kind, "unknown");
  env.client.getSubagentProviders = async () => ({ connectionIds: ["A", "B"] });
  await draft.retry();
  assert.equal(env.accepted.length, 1);
});

void test("provider order is immaterial, but explicit subsets, Automatic and none require a write", async () => {
  for (const ids of [["B", "A"], ["A"], null, []]) {
    const env = fixture(savedSend("preparing", ids));
    const writes: SessionPreparation["connectionIds"][] = [];
    env.client.getSubagentProviders = async () => ({ connectionIds: ["A", "B"] });
    env.client.setSubagentProviders = async (_id, connectionIds) => {
      writes.push(connectionIds);
      return { connectionIds };
    };
    await env.draft().retry();
    assert.deepEqual(writes, ids?.length === 2 ? [] : [ids]);
    assert.equal(env.accepted.length, 1);
  }
});

void test("duplicate settings cannot prevent exact receipt recovery after dispatch", async () => {
  const saved = savedSend("submitting", ["A", "A"]);
  const env = fixture(saved);
  const draft = env.draft();
  await draft.check();
  assert.deepEqual(draft.view.state.attempt, saved.attempt);
  const receipt = accept("chat", saved.attempt.original);
  env.setReceipt(receipt);
  await draft.check();
  assert.deepEqual(env.accepted, [receipt]);
  assert.deepEqual(env.reads, [
    ["chat", "send"],
    ["chat", "send"],
  ]);
  assert.equal(env.submitted.length, 0);
});

void test("Retry after dispatch repeats only the exact submission even with duplicate settings", async () => {
  const saved = savedSend("submitting", ["A", "A"]);
  const env = fixture(saved);
  await env.draft().retry();
  assert.deepEqual(env.reads, [["chat", "send"]]);
  assert.deepEqual(env.submitted, [{ id: "chat", body: saved.attempt.original }]);
  assert.equal(env.prepared.length, 0);
});

void test("first Send after a 500 checks the exact receipt on reload without resubmitting", async () => {
  const env = fixture();
  const submit = env.client.submitMessage;
  env.client.submitMessage = async (id, body) => {
    env.setReceipt(await submit(id, body));
    throw new RequestError(500, null);
  };
  const draft = env.draft();
  draft.editText("hello");
  await draft.send(model, settings);
  assert.equal(draft.editable, false);
  await env.draft().check();
  const { id, body } = env.submitted[0]!;
  assert.deepEqual(env.reads, [[id, body.submissionId]]);
  assert.deepEqual(env.accepted, [accept(id, body)]);
  assert.equal(env.submitted.length, 1);
});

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
  await restored.check();
  assert.equal(restored.view.status.kind, "unknown");
  assert.equal(env.submitted.length, 1);
  const { id, body } = env.submitted[0]!;
  const lookup = [id, body.submissionId];
  assert.deepEqual(env.reads, [lookup, lookup]);
  env.client.submitMessage = originalSubmit;
  await restored.retry();
  assert.deepEqual(env.submitted, [env.submitted[0], env.submitted[0]]);
  assert.equal(env.accepted.length, 1);
  assert.equal(restored.view.state.text, "");
  assert.deepEqual(restored.view.state.imageIds, []);
});

void test("an unconfirmed first-Send Interrupt preserves the journal and permits the same Stop retry", async () => {
  const env = fixture();
  const posted = deferred<{ id: string; submission: UserMessageSubmission }>();
  const response = deferred<UserMessageReceipt>();
  env.client.submitMessage = async (id, submission) => {
    posted.resolve({ id, submission });
    return response.promise;
  };
  const draft = env.draft();
  draft.editText("First message");
  const send = draft.send(model, settings);
  const { id, submission } = await posted.promise;
  try {
    await draft.stop(submission.submissionId, async () => null);
    assert.equal(draft.view.status.kind, "unknown");
    assert.match(draft.view.status.message ?? "", /Interrupt.*confirm/i);
    assert.deepEqual(draft.view.state.attempt?.original, submission);
    assert.equal(draft.canStop(submission.submissionId), true);
    await draft.stop(submission.submissionId, async (_id, operationId) => ({
      operationId,
      status: "prevented",
    }));
    assert.equal(draft.view.status.kind, "refused");
    assert.equal(draft.view.state.text, "First message");
    assert.equal(draft.view.state.attempt, null);
  } finally {
    response.resolve(accept(id, submission));
    await send;
  }
  assert.equal(env.accepted.length, 0);
});

void test("a stale first-Send Interrupt reconciles the exact receipt without waiting for the original POST", async () => {
  const env = fixture();
  const posted = deferred<{ id: string; submission: UserMessageSubmission }>();
  const response = deferred<UserMessageReceipt>();
  env.client.submitMessage = async (id, submission) => {
    posted.resolve({ id, submission });
    return response.promise;
  };
  const draft = env.draft();
  draft.editText("First message");
  const send = draft.send(model, settings);
  const { id, submission } = await posted.promise;
  try {
    const durableReceipt = accept(id, submission);
    env.setReceipt(durableReceipt);
    await draft.stop(submission.submissionId, async (target, operationId) => {
      assert.equal(target, id);
      assert.equal(operationId, submission.submissionId);
      return { operationId, status: "stale" };
    });
    assert.deepEqual(env.accepted, [durableReceipt]);
    assert.equal(draft.view.state.attempt, null);
  } finally {
    response.resolve(accept(id, submission));
    await send;
  }
  assert.equal(env.accepted.length, 1);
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

void test("a first Send rejected with HTTP 400 keeps the editable draft without a receipt read", async () => {
  const env = fixture();
  env.client.submitMessage = async () => {
    throw new RequestError(400, { error: "Invalid image." });
  };
  const draft = env.draft();
  draft.editText("keep this");
  draft.addImage("original-image");
  await draft.send(model, settings);
  assert.match(draft.view.status.message ?? "", /Invalid image/);
  assert.deepEqual(env.reads, []);
  const restored = env.draft();
  assert.equal(restored.editable, true);
  assert.equal(restored.view.state.attempt, null);
  assert.equal(restored.view.state.text, "keep this");
  assert.deepEqual(restored.view.state.imageIds, ["original-image"]);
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

void test("a resolved directory on a prepared chat cannot strand the draft or silently redirect Send", async () => {
  const saved = savedSend("preparing", []);
  const env = fixture(saved);
  env.client.getSnapshot = async (sessionId) =>
    snapshot({ sessionId, historyRevision: 0, workingDirectory: "/physical" });
  env.client.setWorkingDirectory = async () => "/moved";
  const draft = env.draft();
  await draft.retry();
  assert.equal(env.submitted.length, 0);
  assert.equal(draft.editable, true);
  assert.equal(draft.view.state.text, "hello");
  assert.match(draft.view.status.message!, /\/moved/);
  draft.selectDirectory("/moved");
  await draft.send(model, { ...settings, workingDirectory: "/moved" });
  assert.equal(env.accepted[0]?.sessionId, "chat");
});

void test("interrupting a held upload preserves the draft and never submits the abandoned Send", async () => {
  const env = fixture();
  const draft = env.draft();
  draft.editText("keep draft");
  draft.addImage("image");
  const uploading = deferred<AbortSignal>();
  const finish = deferred<void>();
  const upload = env.images.upload;
  env.images.upload = async (id, image, blob, signal?: AbortSignal) => {
    uploading.resolve(signal!);
    await finish.promise;
    return upload(id, image, blob);
  };
  const send = draft.send(model, settings);
  const stopped = draft.stopOperationId!;
  try {
    const signal = await uploading.promise;
    draft.stopPreparation(stopped);
    assert.equal(signal.aborted, true);
    assert.equal(draft.editable, true);
    assert.equal(draft.view.state.text, "keep draft");
    assert.deepEqual(draft.view.state.imageIds, ["image"]);
    draft.editText("next draft");
    env.images.upload = upload;
    await draft.send(model, settings);
    assert.equal(env.submitted[0]?.body.text, "next draft");
    assert.notEqual(env.submitted[0]?.body.submissionId, stopped);
  } finally {
    finish.resolve();
    await send;
  }
  assert.equal(env.submitted.length, 1);
});

void test("interrupting a pending settings write fences it from the next Send", async () => {
  const env = fixture();
  const draft = env.draft();
  draft.editText("draft");
  env.client.submitMessage = async (id, body) => ({
    ...accept(id, body),
    acceptance: "refused",
    refusalReason: "capacity",
    executionId: null,
  });
  await draft.send(model, settings);
  const oldSession = draft.view.state.preparation!.sessionId;
  const setting = deferred<string>();
  const settingStarted = deferred<void>();
  env.client.setWorkingDirectory = async () => {
    settingStarted.resolve();
    return setting.promise;
  };
  const nextSettings = { ...settings, workingDirectory: "/other" };
  const send = draft.send(model, nextSettings);
  try {
    await settingStarted.promise;
    const stopped = draft.stopOperationId!;
    draft.stopPreparation(stopped);
    assert.equal(draft.editable, true);
    assert.equal(env.closed.length, 0);
    draft.editText("corrected");
    const next = draft.send(model, nextSettings);
    const nextSession = draft.view.state.preparation!.sessionId;
    assert.notEqual(nextSession, oldSession);
    draft.stopPreparation(stopped);
    await next;
    assert.equal(draft.view.state.preparation?.sessionId, nextSession);
    assert.equal(draft.view.state.text, "corrected");
  } finally {
    setting.resolve("/other");
    await send;
  }
  assert.deepEqual(env.closed, [oldSession]);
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
