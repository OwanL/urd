import assert from "node:assert/strict";
import test from "node:test";
import {
  canEnqueuePrompt,
  deriveChatStatus,
  rateLimitLabel,
  rateLimitRetryTime,
} from "../../../src/chat/activity/ChatStatus.ts";
import { composerSubmissionState } from "../../../src/chat/composer/ComposerSubmission.ts";
import type { ChatStopState } from "../../../src/chat/ChatCommands.ts";
import { newChat } from "../../../src/chat/ChatState.ts";

import type { ChatState } from "../../../src/chat/ChatState.ts";
import type { LlmSelection } from "../../../src/providers/LlmSelection.ts";
import type { SessionSnapshot } from "../../../src/sessions/SessionSnapshot.ts";
import type { UserMessageSubmission } from "../../../src/sessions/inputs/UserMessageSubmission.ts";
import type { ContinuationSubmission } from "../../../src/sessions/inputs/Continuation.ts";

const sessionId = "10000000-0000-0000-0000-000000000001";
const executionId = "20000000-0000-0000-0000-000000000002";
const otherExecutionId = "20000000-0000-0000-0000-000000000003";
const selection: LlmSelection = {
  connection: {
    id: "50000000-0000-0000-0000-000000000005",
    name: "Saved provider",
    route: "custom",
    api: "openAIResponses",
    endpoint: "http://127.0.0.1:1234/v1/",
    authentication: "none",
  },
  modelId: "saved-model",
  family: "other",
  supportsImages: false,
  contextWindow: null,
  reasoningEffort: null,
};
const latestSelection: LlmSelection = { ...selection, modelId: "latest-model" };
const chat: ChatState = { ...newChat(selection), draft: "Send this message" };

function snapshot(overrides: Partial<SessionSnapshot> = {}): SessionSnapshot {
  return {
    sessionId,
    historyRevision: 7,
    workingDirectory: null,
    canChangeWorkingDirectory: true,
    admissionFenced: false,
    canContinue: false,
    unsettledExecutionId: null,
    stopRequested: false,
    lastSettlement: null,
    latestLlmSelection: latestSelection,
    firstUserPreview: null,
    pendingInputs: [],
    ...overrides,
  };
}

function pendingChat(status: "sending" | "uncertain"): ChatState {
  const original: UserMessageSubmission = {
    submissionId: "30000000-0000-0000-0000-000000000003",
    expectedHistoryRevision: 7,
    text: chat.draft,
    llmSelection: selection,
  };
  return {
    ...chat,
    pending: {
      original,
      draftVersion: chat.draftVersion,
      draftImagesVersion: chat.draftImagesVersion,
      status,
    },
  };
}

void test("rate limit status follows execution precedence and remains truthful after the deadline", () => {
  const retryAt = "2026-11-27T04:00:12.000Z";
  const time = Date.parse(retryAt);
  const running = snapshot({ unsettledExecutionId: executionId, rateLimitRetryAt: retryAt });
  const status = deriveChatStatus(chat, running, undefined, true, true).run.status;
  assert.equal(rateLimitRetryTime(status, running.rateLimitRetryAt), time);
  assert.equal(rateLimitLabel(time, time - 11_001), "Rate limited · retrying in 12s");
  assert.equal(rateLimitLabel(time, time), "Rate limited · retrying…");
  assert.equal(rateLimitLabel(time, time + 5_000), "Rate limited · retrying…");
  assert.equal(rateLimitRetryTime("compacting", retryAt), time);
  assert.equal(rateLimitRetryTime("running", "invalid"), null);
  assert.equal(rateLimitRetryTime("running", null), null);
  for (const overrides of [
    { stopRequested: true },
    { admissionFenced: true },
    { requiresRecovery: true },
    { unsettledExecutionId: null },
  ]) {
    const next = { ...running, ...overrides };
    const nextStatus = deriveChatStatus(chat, next, undefined, true, true).run.status;
    assert.equal(rateLimitRetryTime(nextStatus, next.rateLimitRetryAt), null);
  }
  const stop: ChatStopState = { executionId, pending: true, error: null };
  assert.equal(
    rateLimitRetryTime(deriveChatStatus(chat, running, { stop }, true, true).run.status, retryAt),
    null,
  );
});

void test("an interrupt checkpoint remains resumable while cleanup drains", () => {
  const draining = snapshot({
    unsettledExecutionId: executionId,
    stopRequested: true,
    interruptId: otherExecutionId,
    canContinue: true,
  });
  const state = deriveChatStatus(chat, draining, undefined, true, true);
  assert.equal(state.canContinue, true);
  assert.equal(state.continuationAvailable, true);
});

void test("a local interrupt offers resume before acknowledgement without targeting another run", () => {
  const running = snapshot({ unsettledExecutionId: executionId });
  const stop: ChatStopState = {
    executionId,
    pending: true,
    action: "interrupt",
    error: null,
  };
  const stopping = deriveChatStatus(chat, running, { stop }, true, true);
  assert.equal(stopping.canContinue, true);
  assert.equal(stopping.run.resumeCheckpoint, true);
  assert.equal(stopping.run.interruptConfirmed, false);
  const successor = snapshot({ unsettledExecutionId: otherExecutionId, stopAction: "interrupt" });
  const next = deriveChatStatus(chat, successor, { stop }, true, true);
  assert.equal(next.canContinue, false);
  assert.equal(next.run.resumeCheckpoint, false);
  assert.equal(next.run.stopTarget, successor);
  assert.equal(deriveChatStatus(chat, running, { stop }, false, true).canContinue, false);
});

void test("Stop targets the pending Resume, not the underlying execution", () => {
  const running = snapshot({ unsettledExecutionId: executionId, stopAction: "interrupt" });
  const resuming = { executionId, operationId: otherExecutionId, phase: "admitting" } as const;
  const { run } = deriveChatStatus(chat, running, { resuming }, true, true);
  assert.deepEqual(run.start, { kind: "continuation", operationId: otherExecutionId });
  assert.equal(run.stopTarget, null);
  assert.equal(run.resumeCheckpoint, false);
});

void test("Resume releases a held queue only when there is no execution checkpoint", () => {
  const queueHold = otherExecutionId;
  const held = deriveChatStatus(chat, snapshot(), { queueHold }, true, true);
  assert.equal(held.run.resumeCheckpoint, true);
  assert.equal(held.run.releaseQueue, queueHold);
  const interrupted = snapshot({ interruptId: executionId, canContinue: true });
  const paused = deriveChatStatus(chat, interrupted, { queueHold }, true, true);
  assert.equal(paused.run.interruptId, executionId);
  assert.equal(paused.run.releaseQueue, null);
});

void test("paused chat uses its saved selection until the run ends", () => {
  const paused = snapshot({
    unsettledExecutionId: executionId,
    canContinue: true,
    pauses: [{ reason: "interrupted", providerId: null, providerName: null, agentCount: 1 }],
  });
  const tracked = { ...chat, knownExecutionId: executionId };
  const state = deriveChatStatus(tracked, paused, undefined, true, true);
  assert.equal(state.run.status, "paused");
  assert.equal(state.selection, latestSelection);
  assert.equal(state.selectionLocked, true);
  assert.equal(state.canContinue, true);
  assert.match(state.pausedModelMessage ?? "", /latest-model.*Stop it to change models/);

  const disconnected = deriveChatStatus(
    tracked,
    paused,
    undefined,
    true,
    true,
    false,
    null,
    new Set(),
  );
  assert.equal(disconnected.selectedProviderUnavailable, true);
  assert.equal(disconnected.canContinue, false);
  assert.equal(deriveChatStatus(chat, snapshot(), undefined, true, true).selection, selection);
});

void test("an empty composer submits Continue only when explicitly eligible", () => {
  assert.deepEqual(composerSubmissionState("", false, true, true), {
    action: "continue",
    label: "Continue",
  });
  assert.deepEqual(composerSubmissionState("  ", false, false, false), {
    action: null,
    label: "Send",
  });
  assert.deepEqual(composerSubmissionState("draft", true, true, true), {
    action: "send",
    label: "Send",
  });
  assert.deepEqual(composerSubmissionState("draft", false, true, true), {
    action: null,
    label: "Send",
  });
  assert.deepEqual(composerSubmissionState("", true, true, true, true), {
    action: "send",
    label: "Send",
  });
  assert.deepEqual(composerSubmissionState("", false, true, true, true), {
    action: null,
    label: "Send",
  });
});

void test("queue admission checks the draft, model, recovery and pending receipt", () => {
  const current = snapshot();
  assert.equal(canEnqueuePrompt(chat, current, selection), true);
  assert.equal(canEnqueuePrompt(chat, current, null), false);
  assert.equal(canEnqueuePrompt({ ...chat, draft: "  " }, current, selection), false);
  assert.equal(canEnqueuePrompt({ ...chat, draft: "\uD800" }, current, selection), false);
  assert.equal(canEnqueuePrompt(chat, snapshot({ requiresRecovery: true }), selection), false);
  const sending = { ...chat, pendingPrompt: pendingChat("sending").pending! };
  assert.equal(canEnqueuePrompt(sending, current, selection, undefined, true), false);
  const newer = { ...sending, draft: "next" };
  assert.equal(canEnqueuePrompt(newer, current, selection), false);
  assert.equal(canEnqueuePrompt(newer, current, selection, undefined, true), true);
  const uncertain = { ...newer, pendingPrompt: pendingChat("uncertain").pending! };
  assert.equal(canEnqueuePrompt(uncertain, current, selection, undefined, true), false);
});

void test("only an unselected idle chat inherits the workspace model", () => {
  const fallback = { ...selection, modelId: "remembered-model" };
  const empty = { ...chat, selection: null };
  const unmatched = snapshot({ latestLlmSelection: null });
  const missing = deriveChatStatus(empty, null, undefined, false, true, false, fallback);
  assert.equal(missing.selection, null);
  assert.equal(missing.selectionLocked, true);
  const status = deriveChatStatus(empty, unmatched, undefined, true, true, false, fallback);
  assert.equal(status.selection, fallback);
  assert.equal(
    deriveChatStatus(chat, unmatched, undefined, true, true, false, fallback).selection,
    selection,
  );
  assert.equal(
    deriveChatStatus(empty, snapshot(), undefined, true, true, false, fallback).selection,
    latestSelection,
  );
  assert.equal(
    deriveChatStatus(
      empty,
      { ...unmatched, unsettledExecutionId: executionId },
      undefined,
      true,
      true,
      false,
      fallback,
    ).selection,
    null,
  );
});

void test("a locked picker shows the journaled selection even if a snapshot shows another model", () => {
  const changed = snapshot({ unsettledExecutionId: otherExecutionId });
  const editing = { ...pendingChat("uncertain"), selection: null };
  const send = deriveChatStatus(editing, changed, undefined, true, true);
  assert.equal(send.selectionLocked, true);
  assert.equal(send.selection, selection);

  const continuation: ContinuationSubmission = {
    operationId: "60000000-0000-0000-0000-000000000006",
    expectedHistoryRevision: changed.historyRevision,
    expectedLastExecutionId: executionId,
    resumePaused: false,
    llmSelection: selection,
  };
  const started = {
    ...newChat(null),
    pendingContinuation: { original: continuation, status: "uncertain" as const },
  };
  const continued = deriveChatStatus(started, changed, undefined, true, true);
  assert.equal(continued.selectionLocked, true);
  assert.equal(continued.selection, selection);
});

void test("Continue eligibility requires the core capability, idle session and no local command", () => {
  const settled = snapshot({
    canContinue: true,
    lastSettlement: { executionId, outcome: "completed" },
  });
  const empty = { ...chat, draft: "" };
  const eligible = deriveChatStatus(empty, settled, undefined, true, true);
  assert.equal(eligible.continuationAvailable, true);
  assert.equal(eligible.canContinue, true);

  assert.equal(deriveChatStatus(empty, snapshot(), undefined, true, true).canContinue, false);
  assert.equal(
    deriveChatStatus(
      empty,
      { ...settled, unsettledExecutionId: executionId },
      undefined,
      true,
      true,
    ).canContinue,
    false,
  );
  assert.equal(deriveChatStatus(empty, settled, undefined, false, true).canContinue, false);
  assert.equal(deriveChatStatus(empty, settled, undefined, true, false).canContinue, false);
  assert.equal(deriveChatStatus(empty, settled, undefined, true, true, true).canContinue, false);

  const original: ContinuationSubmission = {
    operationId: "60000000-0000-0000-0000-000000000006",
    expectedHistoryRevision: 7,
    expectedLastExecutionId: executionId,
    resumePaused: false,
    llmSelection: selection,
  };
  const uncertain = deriveChatStatus(
    { ...chat, pendingContinuation: { original, status: "uncertain" } },
    settled,
    undefined,
    true,
    true,
  );
  assert.equal(uncertain.selectionLocked, true);
  assert.equal(uncertain.canContinue, false);
});

void test("a saved chat requires explicit reselection when its provider is no longer available", () => {
  const replacement = {
    ...latestSelection,
    connection: { ...latestSelection.connection, id: "replacement-connection" },
  };
  const availableProviders = new Set([replacement.connection.id]);
  const settled = snapshot({
    canContinue: true,
    lastSettlement: { executionId, outcome: "failed" },
  });
  const savedChat = { ...chat, selection: null };
  const status = (state: ChatState, providers: ReadonlySet<string> | null = availableProviders) =>
    deriveChatStatus(state, settled, undefined, true, true, false, replacement, providers);

  const blocked = status(savedChat);
  assert.equal(blocked.selection, latestSelection);
  assert.equal(blocked.selectedProviderUnavailable, true);
  assert.equal(blocked.canContinue, false);
  assert.equal(blocked.continuationAvailable, true);
  assert.equal(blocked.selectionLocked, false);
  assert.equal(status({ ...savedChat, draft: "" }).canContinue, false);
  assert.equal(status(savedChat, new Set()).selectedProviderUnavailable, true);
  assert.equal(
    status(savedChat, new Set([latestSelection.connection.id])).selectedProviderUnavailable,
    false,
  );
  assert.equal(status(savedChat, null).selectedProviderUnavailable, false);
  assert.equal(status({ ...savedChat, knownExecutionId: executionId }).selectionLocked, true);

  const reselected = status({ ...savedChat, selection: replacement });
  assert.equal(reselected.selection, replacement);
  assert.equal(reselected.selectedProviderUnavailable, false);
  assert.equal(status({ ...savedChat, draft: "", selection: replacement }).canContinue, true);
});

void test("an unavailable provider does not alter the model of an active or pending run", () => {
  const missing = new Set<string>();
  const running = snapshot({ unsettledExecutionId: executionId });
  const active = deriveChatStatus(chat, running, undefined, true, true, false, null, missing);
  assert.equal(active.selectedProviderUnavailable, false);
  assert.equal(active.selection, latestSelection);

  const pending = deriveChatStatus(
    pendingChat("uncertain"),
    snapshot(),
    undefined,
    true,
    true,
    false,
    null,
    missing,
  );
  assert.equal(pending.selectedProviderUnavailable, false);
  assert.equal(pending.selection, selection);
  assert.equal(pending.pendingStatus, "uncertain");
});

void test("active execution steers selection; a blocked run locks without steering it", () => {
  const active = deriveChatStatus(
    { ...chat, knownExecutionId: executionId },
    snapshot({ unsettledExecutionId: executionId }),
    undefined,
    true,
    true,
  );
  assert.equal(active.run.active, true);
  assert.equal(active.selectionLocked, true);
  assert.equal(active.selection, latestSelection);
  assert.equal(active.run.status, "running");

  const draining = snapshot({
    unsettledExecutionId: executionId,
    admissionFenced: true,
    stopRequested: true,
  });
  const fenced = deriveChatStatus(chat, draining, undefined, true, true);
  assert.equal(fenced.run.active, false);
  assert.equal(fenced.run.status, "blocked-run");
  assert.equal(fenced.selectionLocked, true);
  assert.equal(fenced.selection, selection);
  assert.equal(canEnqueuePrompt(chat, draining, selection), true);
});

void test("uncertain submissions and known executions retain their distinct status", () => {
  const uncertain = deriveChatStatus(pendingChat("uncertain"), snapshot(), undefined, true, true);
  assert.equal(uncertain.pendingStatus, "uncertain");
  assert.equal(uncertain.selectionLocked, true);

  const known = deriveChatStatus(
    { ...chat, knownExecutionId: executionId },
    snapshot({ lastSettlement: { executionId: otherExecutionId, outcome: "completed" } }),
    undefined,
    true,
    true,
  );
  assert.equal(known.run.status, "accepted");
  assert.equal(known.run.active, false);
  assert.equal(known.run.working, true);
  assert.equal(known.run.stopTarget?.unsettledExecutionId, executionId);

  const settled = deriveChatStatus(
    { ...chat, knownExecutionId: executionId },
    snapshot({ lastSettlement: { executionId, outcome: "completed" } }),
    undefined,
    true,
    true,
  );
  assert.equal(settled.run.status, null);
  assert.equal(settled.run.stopTarget, null);
});

void test("compaction preserves the running model and prevents Continue", () => {
  const knownChat = { ...chat, knownExecutionId: executionId };
  const running = deriveChatStatus(
    knownChat,
    snapshot({ unsettledExecutionId: executionId }),
    undefined,
    true,
    true,
  );
  assert.equal(running.run.status, "running");

  const compacting = deriveChatStatus(
    knownChat,
    snapshot({ unsettledExecutionId: executionId, isCompacting: true }),
    undefined,
    true,
    true,
  );
  assert.equal(compacting.run.status, "compacting");
  assert.equal(compacting.selectionLocked, true);
  assert.equal(compacting.selection, latestSelection);
  assert.equal(compacting.canContinue, false);
});

void test("manual compaction allows a new selection until a queued run binds it", () => {
  const chosen = { ...selection, modelId: "next-model", reasoningEffort: "low" };
  const nextChat = { ...chat, selection: chosen };
  const manual = snapshot({
    unsettledExecutionId: executionId,
    manualCompactionId: executionId,
    isCompacting: true,
  });
  const unqueued = deriveChatStatus(nextChat, manual, undefined, true, true);
  assert.equal(unqueued.selectionLocked, false);
  assert.equal(unqueued.selection, chosen);
  assert.equal(unqueued.canContinue, false);

  const unavailable = deriveChatStatus(
    nextChat,
    manual,
    undefined,
    true,
    true,
    false,
    null,
    new Set(),
  );
  assert.equal(unavailable.selectedProviderUnavailable, true);

  const head = deriveChatStatus(
    nextChat,
    manual,
    undefined,
    false,
    true,
    false,
    null,
    new Set(),
    selection,
  );
  assert.equal(head.contextSelection, latestSelection);
  assert.equal(head.selection, selection);
  assert.equal(head.selectionLocked, true);
  assert.equal(head.selectedProviderUnavailable, false);

  const queued = deriveChatStatus(
    nextChat,
    {
      ...manual,
      queuedInputExecutionId: otherExecutionId,
      queuedInputLlmSelection: { ...chosen, reasoningEffort: "medium" },
    },
    undefined,
    true,
    true,
  );
  assert.equal(queued.selectionLocked, true);
  assert.equal(queued.selection?.modelId, "next-model");
  assert.equal(queued.selection?.reasoningEffort, "medium");
  assert.equal(queued.canContinue, false);
});

void test("a chat that needs recovery shows only the recovery state", () => {
  const blocked = snapshot({
    admissionFenced: true,
    requiresRecovery: true,
    unsettledExecutionId: executionId,
    stopRequested: true,
    lastSettlement: { executionId: otherExecutionId, outcome: "failed" },
  });
  const stop: ChatStopState = { executionId, pending: true, error: null };
  const status = deriveChatStatus(
    { ...chat, knownExecutionId: executionId },
    blocked,
    { stop },
    true,
    true,
  );
  assert.equal(status.run.status, "recovery-required");
  assert.equal(status.run.stopTarget, null);
  assert.equal(status.run.active, false);
  assert.equal(status.canContinue, false);
  assert.equal(
    deriveChatStatus(chat, { ...blocked, canCloseAfterFailure: true }, { stop }, true, true).run
      .status,
    "recovery-can-close",
  );
});

void test("a blocked chat does not infer a recovery failure", () => {
  const blocked = snapshot({ admissionFenced: true });
  assert.equal(deriveChatStatus(chat, blocked, undefined, true, true).run.status, "blocked");
  assert.equal(
    deriveChatStatus(
      { ...chat, knownExecutionId: executionId },
      { ...blocked, unsettledExecutionId: executionId, stopRequested: true },
      undefined,
      true,
      true,
    ).run.status,
    "blocked-run",
  );
});

void test("stopping takes priority over settlement facts", () => {
  const stop: ChatStopState = { executionId, pending: true, error: null };
  const stopping = deriveChatStatus(
    chat,
    snapshot({
      unsettledExecutionId: executionId,
      lastSettlement: { executionId: otherExecutionId, outcome: "failed" },
    }),
    { stop },
    true,
    true,
  );
  assert.equal(stopping.run.stopId, executionId);
  assert.equal(stopping.run.stopTarget, null);
  assert.equal(stopping.run.status, "stopping");

  const stopRequested = deriveChatStatus(
    chat,
    snapshot({ stopRequested: true, lastSettlement: { executionId, outcome: "failed" } }),
    undefined,
    true,
    true,
  );
  assert.equal(stopRequested.run.status, "stopping");

  const failed = deriveChatStatus(
    chat,
    snapshot({ lastSettlement: { executionId, outcome: "failed" } }),
    undefined,
    true,
    true,
  );
  assert.equal(failed.run.status, "failed");

  const cancelled = deriveChatStatus(
    chat,
    snapshot({ lastSettlement: { executionId, outcome: "cancelled" } }),
    undefined,
    true,
    true,
  );
  assert.equal(cancelled.run.status, "cancelled");
});
