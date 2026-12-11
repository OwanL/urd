import { RequestError } from "../http/RequestError.ts";
import { requestEmpty, requestJson, requestNoContent } from "../http/Requests.ts";
import type {
  SubagentProviderConnectionIds,
  SubagentProviders,
} from "../providers/subagents/SubagentProviderSelection.ts";
import type {
  MessageContentCursor,
  MessageContentPage,
  NotSentPage,
  ToolCallTranscript,
} from "./transcript/Messages.ts";
import type {
  CompactionReceipt,
  ManualCompactionRequest,
  CompactionSummary,
} from "./inputs/Compaction.ts";
import type { PrepassDetails, PrepassDetailsQuery } from "./transcript/Prepass.ts";
import type { ContinuationReceipt, ContinuationSubmission } from "./inputs/Continuation.ts";
import type { MessageEditReceipt, MessageEditSubmission } from "./inputs/MessageEdit.ts";
import type { ActivityCallTarget, ActivityNode } from "./SessionActivity.ts";
import type { SessionIdPage } from "./SessionIdPage.ts";
import type { SessionPreparation, SessionPreparationReceipt } from "./SessionPreparation.ts";
import type { LiveSubagent, SubagentCall } from "./SubagentCall.ts";
import type {
  SessionSnapshot,
  SessionWorkingTime,
  SubagentViewSnapshot,
} from "./SessionSnapshot.ts";
import type { UserQuestion } from "./inputs/UserQuestion.ts";
import type { StopAction, StopReceipt, StopRequest } from "./inputs/Stop.ts";
import type {
  QueueResumeReceipt,
  StartInterruptReceipt,
  StartOperation,
} from "./inputs/StartOperation.ts";
import type { PromptQueue, PromptQueueReceipt } from "./inputs/PromptQueue.ts";
import type { UserMessageReceipt, UserMessageSubmission } from "./inputs/UserMessageSubmission.ts";
import type { PendingUserMessagePresentation } from "./transcript/TranscriptProtocol.ts";

export interface CloseTally {
  readonly day: string;
  readonly count: number;
}

const sendRequestTimeout = 15_000;

// Typed bounded HTTP reads and commands. Page events and receipt reconciliation stay with callers.
export class SessionClient {
  private readonly origin: string;

  constructor(origin: URL) {
    this.origin = origin.origin;
  }

  list(cursor?: string, signal?: AbortSignal): Promise<SessionIdPage> {
    const url = this.url("");
    if (cursor !== undefined) url.searchParams.set("cursor", cursor);
    return requestJson(url, "GET", undefined, signal);
  }

  async create(): Promise<string> {
    const result = await requestJson<{ sessionId: string }>(this.url(""), "POST", {});
    const id = result?.sessionId;
    if (
      typeof id !== "string" ||
      !/^[\da-f]{8}(-[\da-f]{4}){3}-[\da-f]{12}$/i.test(id) ||
      id === "00000000-0000-0000-0000-000000000000"
    )
      throw new TypeError("Server returned an invalid session identity.");
    return id;
  }

  async prepareSession(
    sessionId: string,
    preparation: SessionPreparation,
  ): Promise<SessionPreparationReceipt> {
    const receipt = await requestJson<SessionPreparationReceipt>(
      this.url(`/${encodeURIComponent(sessionId)}/preparation`),
      "PUT",
      preparation,
      AbortSignal.timeout(sendRequestTimeout),
    );
    return checkPreparationReceipt(sessionId, receipt);
  }

  async getSessionPreparation(
    sessionId: string,
    signal?: AbortSignal,
  ): Promise<SessionPreparationReceipt | null> {
    try {
      const receipt = await requestJson<SessionPreparationReceipt>(
        this.url(`/${encodeURIComponent(sessionId)}/preparation`),
        "GET",
        undefined,
        signal,
      );
      return checkPreparationReceipt(sessionId, receipt);
    } catch (cause) {
      if (cause instanceof RequestError && cause.status === 404) return null;
      throw cause;
    }
  }

  async closeSession(sessionId: string): Promise<CloseTally | void> {
    const headers = await requestNoContent(
      this.url(`/${encodeURIComponent(sessionId)}/close`),
      "POST",
      {},
      AbortSignal.timeout(15_000),
    );
    const day = headers.get("X-Urd-Closed-Day");
    const tally = headers.get("X-Urd-Closed-Today");
    if (!day || !/^\d{4}-\d{2}-\d{2}$/.test(day) || !tally || !/^[1-9]\d*$/.test(tally)) return;
    const count = Number(tally);
    if (Number.isSafeInteger(count)) return { day, count };
  }

  getSnapshot(sessionId: string, signal?: AbortSignal): Promise<SessionSnapshot> {
    return requestJson(
      this.url(`/${encodeURIComponent(sessionId)}/snapshot`),
      "GET",
      undefined,
      signal,
    );
  }

  getAgentTime(sessionId: string, signal?: AbortSignal): Promise<SessionWorkingTime | null> {
    return requestJson(
      this.url(`/${encodeURIComponent(sessionId)}/agent-time`),
      "GET",
      undefined,
      signal,
    );
  }

  getActivity(
    rootId: string,
    executionId: string,
    signal?: AbortSignal,
  ): Promise<ActivityNode | null> {
    const url = this.url(`/${encodeURIComponent(rootId)}/activity`);
    url.searchParams.set("executionId", executionId);
    return requestJson(url, "GET", undefined, signal);
  }

  async cancelActivityCall(
    rootId: string,
    target: ActivityCallTarget,
  ): Promise<{ requested: true }> {
    const result = await requestJson<{ requested: true }>(
      this.url(`/${encodeURIComponent(rootId)}/activity/cancel`),
      "POST",
      target,
      AbortSignal.timeout(15_000),
    );
    if (result?.requested !== true) throw new TypeError("Invalid activity stop acknowledgement.");
    return result;
  }

  getUserQuestions(sessionId: string, signal?: AbortSignal): Promise<UserQuestion[]> {
    return requestJson(
      this.url(`/${encodeURIComponent(sessionId)}/user-questions`),
      "GET",
      undefined,
      signal,
    );
  }

  answerUserQuestion(sessionId: string, id: string, answer: string): Promise<{ answer: string }> {
    return requestJson(
      this.url(`/${encodeURIComponent(sessionId)}/user-questions/${encodeURIComponent(id)}/answer`),
      "POST",
      { answer },
    );
  }

  getLiveSubagents(rootId: string, signal: AbortSignal): Promise<readonly LiveSubagent[]> {
    return requestJson(
      this.url(`/${encodeURIComponent(rootId)}/subagents/live`),
      "GET",
      undefined,
      signal,
    );
  }

  getSubagentView(sessionId: string, signal: AbortSignal): Promise<SubagentViewSnapshot> {
    return requestJson(
      this.url(`/${encodeURIComponent(sessionId)}/subagent-view`),
      "GET",
      undefined,
      signal,
    );
  }

  async getSubagentForCall(
    parentId: string,
    requestId: string,
    callId: string,
    signal?: AbortSignal,
  ): Promise<SubagentCall | null> {
    const path = `/${encodeURIComponent(parentId)}/subagents/by-call/${encodeURIComponent(requestId)}/${encodeURIComponent(callId)}`;
    try {
      return await requestJson(this.url(path), "GET", undefined, signal);
    } catch (failure) {
      if (failure instanceof RequestError && failure.status === 404) return null;
      throw failure;
    }
  }

  getSubagentProviders(sessionId: string, signal?: AbortSignal): Promise<SubagentProviders> {
    return requestJson(
      this.url(`/${encodeURIComponent(sessionId)}/subagent-providers`),
      "GET",
      undefined,
      signal,
    );
  }

  setSubagentProviders(
    sessionId: string,
    connectionIds: SubagentProviderConnectionIds,
  ): Promise<SubagentProviders> {
    return requestJson(this.url(`/${encodeURIComponent(sessionId)}/subagent-providers`), "POST", {
      connectionIds,
    });
  }

  async setWorkingDirectory(sessionId: string, workingDirectory: string): Promise<string> {
    const result = await requestJson<{ workingDirectory: string }>(
      this.url(`/${encodeURIComponent(sessionId)}/working-directory`),
      "POST",
      { workingDirectory },
    );
    if (typeof result?.workingDirectory !== "string" || !result.workingDirectory)
      throw new TypeError("Server returned an invalid working directory.");
    return result.workingDirectory;
  }

  getNotSent(sessionId: string, cursor?: string, signal?: AbortSignal): Promise<NotSentPage> {
    const url = this.url(`/${encodeURIComponent(sessionId)}/not-sent`);
    if (cursor !== undefined) url.searchParams.set("cursor", cursor);
    return requestJson(url, "GET", undefined, signal);
  }

  async readToolCallTranscript(
    sessionId: string,
    requestId: string,
    callId: string,
    options: { expectedHistoryRevision: number; returned: boolean; full: boolean },
    signal?: AbortSignal,
  ): Promise<ToolCallTranscript | null> {
    const path =
      `/${encodeURIComponent(sessionId)}/tool-calls/${encodeURIComponent(requestId)}` +
      `/${encodeURIComponent(callId)}`;
    const url = this.url(path);
    url.search = new URLSearchParams({
      expectedHistoryRevision: String(options.expectedHistoryRevision),
      returned: String(options.returned),
      full: String(options.full),
    }).toString();
    try {
      return await requestJson(url, "GET", undefined, signal);
    } catch (failure) {
      if (failure instanceof RequestError && failure.status === 404) return null;
      throw failure;
    }
  }

  revealPath(path: string): Promise<void> {
    return requestEmpty(new URL("/api/files/reveal", this.origin), "POST", { path });
  }

  getMessageContent(
    sessionId: string,
    cursor: MessageContentCursor,
    signal?: AbortSignal,
  ): Promise<MessageContentPage> {
    const url = this.url(`/${encodeURIComponent(sessionId)}/content`);
    const { message, segmentIndex, utf8Offset } = cursor;
    url.search = new URLSearchParams({
      executionId: message.executionId,
      messageId: message.messageId,
      role: message.role,
      historyRevision: String(message.historyRevision),
      segmentIndex: String(segmentIndex),
      utf8Offset: String(utf8Offset),
    }).toString();
    return requestJson(url, "GET", undefined, signal);
  }

  continueSession(
    sessionId: string,
    submission: ContinuationSubmission,
  ): Promise<ContinuationReceipt> {
    return requestJson(
      this.url(`/${encodeURIComponent(sessionId)}/continuations`),
      "POST",
      submission,
      AbortSignal.timeout(sendRequestTimeout),
    );
  }

  interruptStart(sessionId: string, start: StartOperation): Promise<StartInterruptReceipt> {
    const endpoint = {
      message: "message-submissions",
      continuation: "continuations",
      queue: "prompt-queue",
      queueResume: "prompt-queue/resumptions",
    }[start.kind];
    const path = `/${encodeURIComponent(sessionId)}/${endpoint}/${encodeURIComponent(start.operationId)}/interrupt`;
    return requestJson(this.url(path), "POST", {}, AbortSignal.timeout(sendRequestTimeout));
  }

  resumePromptQueue(
    sessionId: string,
    interruptId: string,
    operationId: string,
  ): Promise<QueueResumeReceipt> {
    const path = `/${encodeURIComponent(sessionId)}/prompt-queue/interrupts/${encodeURIComponent(interruptId)}/resume/${encodeURIComponent(operationId)}`;
    return requestJson(this.url(path), "POST", {}, AbortSignal.timeout(sendRequestTimeout));
  }

  getPromptQueueResumeReceipt(
    sessionId: string,
    operationId: string,
    signal?: AbortSignal,
  ): Promise<QueueResumeReceipt | null> {
    const path = `/${encodeURIComponent(sessionId)}/prompt-queue/resumptions/${encodeURIComponent(operationId)}`;
    return requestJson(this.url(path), "GET", undefined, signal);
  }

  getContinuationReceipt(
    sessionId: string,
    operationId: string,
    signal?: AbortSignal,
  ): Promise<ContinuationReceipt | null> {
    return requestJson(
      this.url(
        `/${encodeURIComponent(sessionId)}/continuations/${encodeURIComponent(operationId)}`,
      ),
      "GET",
      undefined,
      signal,
    );
  }

  async removePendingInput(
    sessionId: string,
    executionId: string,
    submissionId: string,
  ): Promise<boolean> {
    const path =
      `/${encodeURIComponent(sessionId)}/executions/${encodeURIComponent(executionId)}` +
      `/pending-inputs/${encodeURIComponent(submissionId)}/remove`;
    const result = await requestJson<unknown>(this.url(path), "POST", {});
    if (typeof result !== "boolean")
      throw new TypeError("Server returned an invalid removal result.");
    return result;
  }

  getPromptQueue(sessionId: string, signal?: AbortSignal): Promise<PromptQueue> {
    return requestJson(this.promptQueueUrl(sessionId), "GET", undefined, signal);
  }

  enqueuePrompt(sessionId: string, submission: UserMessageSubmission): Promise<PromptQueueReceipt> {
    return requestJson(
      this.promptQueueUrl(sessionId),
      "POST",
      submission,
      AbortSignal.timeout(sendRequestTimeout),
    );
  }

  async getPromptQueueReceipt(
    sessionId: string,
    submissionId: string,
    signal?: AbortSignal,
  ): Promise<PromptQueueReceipt | null> {
    const deadline = AbortSignal.timeout(sendRequestTimeout);
    try {
      return await requestJson(
        this.promptQueueUrl(sessionId, submissionId),
        "GET",
        undefined,
        signal ? AbortSignal.any([signal, deadline]) : deadline,
      );
    } catch (cause) {
      if (cause instanceof RequestError && cause.status === 404) return null;
      throw cause;
    }
  }

  removeQueuedPrompt(sessionId: string, submissionId: string): Promise<void> {
    return requestEmpty(
      this.promptQueueUrl(sessionId, submissionId),
      "DELETE",
      undefined,
      AbortSignal.timeout(sendRequestTimeout),
    );
  }

  clearPromptQueue(sessionId: string): Promise<void> {
    return requestEmpty(
      this.promptQueueUrl(sessionId),
      "DELETE",
      undefined,
      AbortSignal.timeout(sendRequestTimeout),
    );
  }

  submitMessage(sessionId: string, submission: UserMessageSubmission): Promise<UserMessageReceipt> {
    // A missing acknowledgement does not establish whether the server accepted the Send.
    return requestJson(
      this.url(`/${encodeURIComponent(sessionId)}/message-submissions`),
      "POST",
      submission,
      AbortSignal.timeout(sendRequestTimeout),
    );
  }

  getMessageReceipt(
    sessionId: string,
    submissionId: string,
    signal?: AbortSignal,
  ): Promise<UserMessageReceipt | null> {
    const path = `/${encodeURIComponent(sessionId)}/message-submissions/${encodeURIComponent(submissionId)}`;
    const deadline = AbortSignal.timeout(sendRequestTimeout);
    return requestJson(
      this.url(path),
      "GET",
      undefined,
      signal ? AbortSignal.any([signal, deadline]) : deadline,
    );
  }

  getPendingUserMessagePresentation(
    sessionId: string,
    submissionId: string,
    signal: AbortSignal,
  ): Promise<PendingUserMessagePresentation> {
    const path = `/${encodeURIComponent(sessionId)}/message-submissions/${encodeURIComponent(submissionId)}/presentation`;
    return requestJson(this.url(path), "GET", undefined, signal);
  }

  async getPendingInputText(
    sessionId: string,
    submissionId: string,
    signal?: AbortSignal,
  ): Promise<string> {
    const receipt = await this.getMessageReceipt(sessionId, submissionId, signal);
    if (
      !receipt ||
      receipt.sessionId !== sessionId ||
      receipt.submission.submissionId !== submissionId ||
      receipt.acceptance !== "accepted" ||
      typeof receipt.submission.text !== "string"
    )
      throw new Error("Pending input is unavailable.");
    return receipt.submission.text;
  }

  editMessage(sessionId: string, submission: MessageEditSubmission): Promise<MessageEditReceipt> {
    return requestJson(
      this.url(`/${encodeURIComponent(sessionId)}/message-edits`),
      "POST",
      submission,
    );
  }

  getMessageEditReceipt(
    sessionId: string,
    operationId: string,
    signal?: AbortSignal,
  ): Promise<MessageEditReceipt | null> {
    return requestJson(
      this.url(
        `/${encodeURIComponent(sessionId)}/message-edits/${encodeURIComponent(operationId)}`,
      ),
      "GET",
      undefined,
      signal,
    );
  }

  stopExecution(
    sessionId: string,
    executionId: string,
    expectedAction: StopAction,
    expectedResumeOperationId?: string,
    expectedInterruptId?: string,
  ): Promise<StopReceipt> {
    const path = `/${encodeURIComponent(sessionId)}/executions/${encodeURIComponent(executionId)}/stop`;
    const request: StopRequest = {
      expectedAction,
      ...(expectedResumeOperationId === undefined ? {} : { expectedResumeOperationId }),
      ...(expectedInterruptId === undefined ? {} : { expectedInterruptId }),
    };
    return requestJson(this.url(path), "POST", request, AbortSignal.timeout(sendRequestTimeout));
  }

  startCompaction(
    sessionId: string,
    submission: ManualCompactionRequest,
  ): Promise<CompactionReceipt> {
    return requestJson(
      this.url(`/${encodeURIComponent(sessionId)}/compactions`),
      "POST",
      submission,
    );
  }

  cancelCompaction(sessionId: string, operationId: string): Promise<CompactionReceipt> {
    const path =
      `/${encodeURIComponent(sessionId)}/compactions/operations/` + encodeURIComponent(operationId);
    return requestJson(this.url(path), "DELETE", {});
  }

  getCompactionOperation(
    sessionId: string,
    operationId: string,
    signal?: AbortSignal,
  ): Promise<CompactionReceipt | null> {
    const path =
      `/${encodeURIComponent(sessionId)}/compactions/operations/` + encodeURIComponent(operationId);
    return requestJson(this.url(path), "GET", undefined, signal);
  }

  getCompactionSummary(
    sessionId: string,
    compactionId: string,
    expectedHistoryRevision: number,
    signal?: AbortSignal,
  ): Promise<CompactionSummary> {
    const url = this.url(
      `/${encodeURIComponent(sessionId)}/compactions/${encodeURIComponent(compactionId)}`,
    );
    url.searchParams.set("expectedHistoryRevision", String(expectedHistoryRevision));
    return requestJson(url, "GET", undefined, signal);
  }

  getPrepassDetails(
    sessionId: string,
    query: PrepassDetailsQuery,
    signal?: AbortSignal,
  ): Promise<PrepassDetails> {
    if (!Number.isSafeInteger(query.historyRevision) || query.historyRevision < 0)
      throw new TypeError("Prepass revision must be a nonnegative integer.");
    for (const offset of [query.candidateOffset, query.resultOffset])
      if (!Number.isSafeInteger(offset)) throw new TypeError("Prepass offsets must be integers.");
    const url = this.url(
      `/${encodeURIComponent(sessionId)}/prepass/${encodeURIComponent(query.boundaryId)}` +
        `/${encodeURIComponent(query.category)}`,
    );
    url.searchParams.set("historyRevision", String(query.historyRevision));
    url.searchParams.set("candidateOffset", String(query.candidateOffset));
    url.searchParams.set("resultOffset", String(query.resultOffset));
    return requestJson(url, "GET", undefined, signal);
  }

  private promptQueueUrl(sessionId: string, submissionId?: string): URL {
    const queue = `/${encodeURIComponent(sessionId)}/prompt-queue`;
    return this.url(
      submissionId === undefined ? queue : `${queue}/${encodeURIComponent(submissionId)}`,
    );
  }

  private url(path: string): URL {
    return new URL(`/api/sessions${path}`, this.origin);
  }
}

function checkPreparationReceipt(
  sessionId: string,
  receipt: SessionPreparationReceipt,
): SessionPreparationReceipt {
  if (
    receipt?.sessionId !== sessionId ||
    (receipt.status !== "prepared" && receipt.status !== "visible")
  )
    throw new TypeError("Server returned an invalid chat preparation acknowledgement.");
  return receipt;
}
