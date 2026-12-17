import { isNonEmptyUuid } from "../Uuid.ts";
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

function commandDeadline(): AbortSignal {
  return AbortSignal.timeout(sendRequestTimeout);
}

function receiptDeadline(signal?: AbortSignal): AbortSignal {
  const deadline = commandDeadline();
  return signal ? AbortSignal.any([signal, deadline]) : deadline;
}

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
    if (!isNonEmptyUuid(id)) throw new TypeError("Server returned an invalid session identity.");
    return id;
  }

  async prepareSession(
    sessionId: string,
    preparation: SessionPreparation,
  ): Promise<SessionPreparationReceipt> {
    const receipt = await this.command<SessionPreparationReceipt>(
      sessionId,
      ["preparation"],
      "PUT",
      preparation,
      commandDeadline(),
    );
    return checkPreparationReceipt(sessionId, receipt);
  }

  getSessionPreparation(
    sessionId: string,
    signal?: AbortSignal,
  ): Promise<SessionPreparationReceipt | null> {
    return this.get<SessionPreparationReceipt>(sessionId, ["preparation"], signal)
      .then((receipt) => checkPreparationReceipt(sessionId, receipt))
      .catch(optionalRead404);
  }

  async closeSession(sessionId: string): Promise<CloseTally | void> {
    const headers = await requestNoContent(
      this.sessionUrl(sessionId, "close"),
      "POST",
      {},
      commandDeadline(),
    );
    const day = headers.get("X-Urd-Closed-Day");
    const tally = headers.get("X-Urd-Closed-Today");
    if (!day || !/^\d{4}-\d{2}-\d{2}$/.test(day) || !tally || !/^[1-9]\d*$/.test(tally)) return;
    const count = Number(tally);
    if (Number.isSafeInteger(count)) return { day, count };
  }

  getSnapshot(sessionId: string, signal?: AbortSignal): Promise<SessionSnapshot> {
    return this.get(sessionId, ["snapshot"], signal);
  }

  getAgentTime(sessionId: string, signal?: AbortSignal): Promise<SessionWorkingTime | null> {
    return this.get(sessionId, ["agent-time"], signal);
  }

  getActivity(
    rootId: string,
    executionId: string,
    signal?: AbortSignal,
  ): Promise<ActivityNode | null> {
    const url = this.sessionUrl(rootId, "activity");
    url.searchParams.set("executionId", executionId);
    return requestJson(url, "GET", undefined, signal);
  }

  async cancelActivityCall(
    rootId: string,
    target: ActivityCallTarget,
  ): Promise<{ requested: true }> {
    const result = await this.command<{ requested: true }>(
      rootId,
      ["activity", "cancel"],
      "POST",
      target,
      commandDeadline(),
    );
    if (result?.requested !== true) throw new TypeError("Invalid activity stop acknowledgement.");
    return result;
  }

  getUserQuestions(sessionId: string, signal?: AbortSignal): Promise<UserQuestion[]> {
    return this.get(sessionId, ["user-questions"], signal);
  }

  answerUserQuestion(sessionId: string, id: string, answer: string): Promise<{ answer: string }> {
    return this.command(sessionId, ["user-questions", id, "answer"], "POST", { answer });
  }

  getLiveSubagents(rootId: string, signal: AbortSignal): Promise<readonly LiveSubagent[]> {
    return this.get(rootId, ["subagents", "live"], signal);
  }

  getSubagentView(sessionId: string, signal: AbortSignal): Promise<SubagentViewSnapshot> {
    return this.get(sessionId, ["subagent-view"], signal);
  }

  getSubagentForCall(
    parentId: string,
    requestId: string,
    callId: string,
    signal?: AbortSignal,
  ): Promise<SubagentCall | null> {
    return this.get<SubagentCall>(
      parentId,
      ["subagents", "by-call", requestId, callId],
      signal,
    ).catch(optionalRead404);
  }

  getSubagentProviders(sessionId: string, signal?: AbortSignal): Promise<SubagentProviders> {
    return this.get(sessionId, ["subagent-providers"], signal);
  }

  setSubagentProviders(
    sessionId: string,
    connectionIds: SubagentProviderConnectionIds,
  ): Promise<SubagentProviders> {
    return this.command(sessionId, ["subagent-providers"], "POST", { connectionIds });
  }

  async setWorkingDirectory(sessionId: string, workingDirectory: string): Promise<string> {
    const result = await this.command<{ workingDirectory: string }>(
      sessionId,
      ["working-directory"],
      "POST",
      { workingDirectory },
    );
    if (typeof result?.workingDirectory !== "string" || !result.workingDirectory)
      throw new TypeError("Server returned an invalid working directory.");
    return result.workingDirectory;
  }

  getNotSent(sessionId: string, cursor?: string, signal?: AbortSignal): Promise<NotSentPage> {
    const url = this.sessionUrl(sessionId, "not-sent");
    if (cursor !== undefined) url.searchParams.set("cursor", cursor);
    return requestJson(url, "GET", undefined, signal);
  }

  readToolCallTranscript(
    sessionId: string,
    requestId: string,
    callId: string,
    options: { expectedHistoryRevision: number; returned: boolean; full: boolean },
    signal?: AbortSignal,
  ): Promise<ToolCallTranscript | null> {
    const url = this.sessionUrl(sessionId, "tool-calls", requestId, callId);
    url.search = new URLSearchParams({
      expectedHistoryRevision: String(options.expectedHistoryRevision),
      returned: String(options.returned),
      full: String(options.full),
    }).toString();
    return requestJson<ToolCallTranscript>(url, "GET", undefined, signal).catch(optionalRead404);
  }

  getMessageContent(
    sessionId: string,
    cursor: MessageContentCursor,
    signal?: AbortSignal,
  ): Promise<MessageContentPage> {
    const url = this.sessionUrl(sessionId, "content");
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
    return this.command(sessionId, ["continuations"], "POST", submission, commandDeadline());
  }

  interruptStart(sessionId: string, start: StartOperation): Promise<StartInterruptReceipt> {
    const endpoint = {
      message: ["message-submissions"],
      continuation: ["continuations"],
      queue: ["prompt-queue"],
      queueResume: ["prompt-queue", "resumptions"],
    }[start.kind];
    return this.command(
      sessionId,
      [...endpoint, start.operationId, "interrupt"],
      "POST",
      {},
      commandDeadline(),
    );
  }

  resumePromptQueue(
    sessionId: string,
    interruptId: string,
    operationId: string,
  ): Promise<QueueResumeReceipt> {
    return this.command(
      sessionId,
      ["prompt-queue", "interrupts", interruptId, "resume", operationId],
      "POST",
      {},
      commandDeadline(),
    );
  }

  getPromptQueueResumeReceipt(
    sessionId: string,
    operationId: string,
    signal?: AbortSignal,
  ): Promise<QueueResumeReceipt | null> {
    return this.get(sessionId, ["prompt-queue", "resumptions", operationId], signal);
  }

  getContinuationReceipt(
    sessionId: string,
    operationId: string,
    signal?: AbortSignal,
  ): Promise<ContinuationReceipt | null> {
    return this.get(sessionId, ["continuations", operationId], signal);
  }

  async removePendingInput(
    sessionId: string,
    executionId: string,
    submissionId: string,
  ): Promise<boolean> {
    const result = await this.command<unknown>(
      sessionId,
      ["executions", executionId, "pending-inputs", submissionId, "remove"],
      "POST",
      {},
    );
    if (typeof result !== "boolean")
      throw new TypeError("Server returned an invalid removal result.");
    return result;
  }

  getPromptQueue(sessionId: string, signal?: AbortSignal): Promise<PromptQueue> {
    return this.get(sessionId, ["prompt-queue"], signal);
  }

  enqueuePrompt(sessionId: string, submission: UserMessageSubmission): Promise<PromptQueueReceipt> {
    return this.command(sessionId, ["prompt-queue"], "POST", submission, commandDeadline());
  }

  getPromptQueueReceipt(
    sessionId: string,
    submissionId: string,
    signal?: AbortSignal,
  ): Promise<PromptQueueReceipt | null> {
    return this.get<PromptQueueReceipt>(
      sessionId,
      ["prompt-queue", submissionId],
      receiptDeadline(signal),
    ).catch(optionalRead404);
  }

  removeQueuedPrompt(sessionId: string, submissionId: string): Promise<void> {
    return requestEmpty(
      this.sessionUrl(sessionId, "prompt-queue", submissionId),
      "DELETE",
      undefined,
      commandDeadline(),
    );
  }

  clearPromptQueue(sessionId: string): Promise<void> {
    return requestEmpty(
      this.sessionUrl(sessionId, "prompt-queue"),
      "DELETE",
      undefined,
      commandDeadline(),
    );
  }

  submitMessage(sessionId: string, submission: UserMessageSubmission): Promise<UserMessageReceipt> {
    // A missing acknowledgement does not establish whether the server accepted the Send.
    return this.command(sessionId, ["message-submissions"], "POST", submission, commandDeadline());
  }

  getMessageReceipt(
    sessionId: string,
    submissionId: string,
    signal?: AbortSignal,
  ): Promise<UserMessageReceipt | null> {
    return this.get(sessionId, ["message-submissions", submissionId], receiptDeadline(signal));
  }

  getPendingUserMessagePresentation(
    sessionId: string,
    submissionId: string,
    signal: AbortSignal,
  ): Promise<PendingUserMessagePresentation> {
    return this.get(sessionId, ["message-submissions", submissionId, "presentation"], signal);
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
    return this.command(sessionId, ["message-edits"], "POST", submission);
  }

  getMessageEditReceipt(
    sessionId: string,
    operationId: string,
    signal?: AbortSignal,
  ): Promise<MessageEditReceipt | null> {
    return this.get(sessionId, ["message-edits", operationId], signal);
  }

  stopExecution(
    sessionId: string,
    executionId: string,
    expectedAction: StopAction,
    expectedResumeOperationId?: string,
    expectedInterruptId?: string,
  ): Promise<StopReceipt> {
    const request: StopRequest = {
      expectedAction,
      ...(expectedResumeOperationId === undefined ? {} : { expectedResumeOperationId }),
      ...(expectedInterruptId === undefined ? {} : { expectedInterruptId }),
    };
    return this.command(
      sessionId,
      ["executions", executionId, "stop"],
      "POST",
      request,
      commandDeadline(),
    );
  }

  startCompaction(
    sessionId: string,
    submission: ManualCompactionRequest,
  ): Promise<CompactionReceipt> {
    return this.command(sessionId, ["compactions"], "POST", submission);
  }

  cancelCompaction(sessionId: string, operationId: string): Promise<CompactionReceipt> {
    return this.command(sessionId, ["compactions", "operations", operationId], "DELETE", {});
  }

  getCompactionOperation(
    sessionId: string,
    operationId: string,
    signal?: AbortSignal,
  ): Promise<CompactionReceipt | null> {
    return this.get(sessionId, ["compactions", "operations", operationId], signal);
  }

  getCompactionSummary(
    sessionId: string,
    compactionId: string,
    expectedHistoryRevision: number,
    signal?: AbortSignal,
  ): Promise<CompactionSummary> {
    const url = this.sessionUrl(sessionId, "compactions", compactionId);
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
    const url = this.sessionUrl(sessionId, "prepass", query.boundaryId, query.category);
    url.searchParams.set("historyRevision", String(query.historyRevision));
    url.searchParams.set("candidateOffset", String(query.candidateOffset));
    url.searchParams.set("resultOffset", String(query.resultOffset));
    return requestJson(url, "GET", undefined, signal);
  }

  private get<T>(sessionId: string, segments: readonly string[], signal?: AbortSignal): Promise<T> {
    return requestJson(this.sessionUrl(sessionId, ...segments), "GET", undefined, signal);
  }

  private command<T>(
    sessionId: string,
    segments: readonly string[],
    method: "POST" | "PUT" | "DELETE",
    body: unknown,
    signal?: AbortSignal,
  ): Promise<T> {
    return requestJson(this.sessionUrl(sessionId, ...segments), method, body, signal);
  }

  private sessionUrl(sessionId: string, ...segments: string[]): URL {
    return this.url(`/${[sessionId, ...segments].map(encodeURIComponent).join("/")}`);
  }

  private url(path: string): URL {
    return new URL(`/api/sessions${path}`, this.origin);
  }
}

function optionalRead404(cause: unknown): null {
  if (cause instanceof RequestError && cause.status === 404) return null;
  throw cause;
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
