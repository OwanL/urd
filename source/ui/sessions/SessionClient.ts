import { RequestError } from "../http/RequestError.ts";
import { requestEmpty } from "../http/Requests.ts";
import { requestJson } from "../http/Requests.ts";
import type {
  SubagentProviderConnectionIds,
  SubagentProviders,
} from "../providers/subagents/SubagentProviderSelection.ts";
import type {
  MessageContentCursor,
  MessageContentPage,
  NotSentPage,
  TranscriptEntryRef,
  TranscriptHistoryPage,
  TranscriptHistoryQuery,
  ToolCallTranscript,
  TranscriptPositionSummary,
  TranscriptPositionWindow,
  TranscriptPromptPage,
  TranscriptPromptPageQuery,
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
import type { StopAction, StopReceipt } from "./inputs/Stop.ts";
import type { UserMessageReceipt, UserMessageSubmission } from "./inputs/UserMessageSubmission.ts";

function readPositionWindow(
  url: URL,
  signal?: AbortSignal,
  openWork?: readonly string[],
): Promise<TranscriptPositionWindow> {
  if (openWork) {
    url.searchParams.set("foldWork", "true");
    // Keep large sets of explicit choices out of the HTTP request line.
    if (openWork.length > 128) return requestJson(url, "POST", openWork, signal);
    if (openWork.length) url.searchParams.set("openWork", openWork.join(","));
  }
  return requestJson(url, "GET", undefined, signal);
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

  closeSession(sessionId: string): Promise<void> {
    return requestEmpty(
      this.url(`/${encodeURIComponent(sessionId)}/close`),
      "POST",
      {},
      AbortSignal.timeout(15_000),
    );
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

  getHistory(
    sessionId: string,
    query: TranscriptHistoryQuery,
    signal?: AbortSignal,
  ): Promise<TranscriptHistoryPage> {
    const url = this.url(`/${encodeURIComponent(sessionId)}/history`);
    url.searchParams.set("mode", query.mode);
    url.searchParams.set("expectedHistoryRevision", String(query.expectedHistoryRevision));
    if (query.mode !== "latest") {
      const { anchor } = query;
      if (anchor.historyRevision !== query.expectedHistoryRevision)
        throw new TypeError("History anchor must belong to the expected revision.");
      url.searchParams.set("executionId", anchor.executionId);
      url.searchParams.set("entryId", anchor.entryId);
      url.searchParams.set("kind", anchor.kind);
    }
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

  getPositionSummary(
    sessionId: string,
    expectedHistoryRevision: number,
    signal?: AbortSignal,
  ): Promise<TranscriptPositionSummary> {
    const url = this.url(`/${encodeURIComponent(sessionId)}/positions`);
    url.searchParams.set("expectedHistoryRevision", String(expectedHistoryRevision));
    return requestJson(url, "GET", undefined, signal);
  }

  locatePosition(
    sessionId: string,
    expectedHistoryRevision: number,
    fraction: number,
    signal?: AbortSignal,
    openWork?: readonly string[],
  ): Promise<TranscriptPositionWindow> {
    if (!Number.isFinite(fraction) || fraction < 0 || fraction > 1)
      throw new TypeError("Position fraction must be between 0 and 1.");
    const url = this.url(`/${encodeURIComponent(sessionId)}/positions/locate`);
    url.search = new URLSearchParams({
      expectedHistoryRevision: String(expectedHistoryRevision),
      fraction: String(fraction),
    }).toString();
    return readPositionWindow(url, signal, openWork);
  }

  getEntryPosition(
    sessionId: string,
    entry: TranscriptEntryRef,
    signal?: AbortSignal,
    openWork?: readonly string[],
  ): Promise<TranscriptPositionWindow> {
    const url = this.url(
      `/${encodeURIComponent(sessionId)}/positions/entries/${encodeURIComponent(entry.executionId)}/${encodeURIComponent(entry.entryId)}`,
    );
    url.search = new URLSearchParams({
      expectedHistoryRevision: String(entry.historyRevision),
      kind: entry.kind,
    }).toString();
    return readPositionWindow(url, signal, openWork);
  }

  getPromptMarkers(
    sessionId: string,
    query: TranscriptPromptPageQuery,
    signal?: AbortSignal,
  ): Promise<TranscriptPromptPage> {
    if (
      query.afterRank !== undefined &&
      (!Number.isSafeInteger(query.afterRank) || query.afterRank < 0)
    )
      throw new TypeError("Prompt cursor must be a nonnegative rank.");
    if (
      query.limit !== undefined &&
      (!Number.isInteger(query.limit) || query.limit < 1 || query.limit > 60)
    )
      throw new TypeError("Prompt page limit must be between 1 and 60.");
    const url = this.url(`/${encodeURIComponent(sessionId)}/positions/prompts`);
    url.searchParams.set("expectedHistoryRevision", String(query.expectedHistoryRevision));
    if (query.afterRank !== undefined) url.searchParams.set("afterRank", String(query.afterRank));
    if (query.limit !== undefined) url.searchParams.set("limit", String(query.limit));
    return requestJson(url, "GET", undefined, signal);
  }

  activatePrompt(
    sessionId: string,
    prompt: TranscriptEntryRef,
    signal?: AbortSignal,
  ): Promise<TranscriptPositionWindow> {
    if (
      prompt.kind !== "user" ||
      !Number.isSafeInteger(prompt.historyRevision) ||
      prompt.historyRevision < 0
    )
      throw new TypeError("Prompt activation requires a user entry from a valid history revision.");
    const path =
      `/${encodeURIComponent(sessionId)}/positions/prompts/${encodeURIComponent(prompt.executionId)}` +
      `/${encodeURIComponent(prompt.entryId)}`;
    const url = this.url(path);
    url.searchParams.set("expectedHistoryRevision", String(prompt.historyRevision));
    return requestJson(url, "GET", undefined, signal);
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
    );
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

  submitMessage(sessionId: string, submission: UserMessageSubmission): Promise<UserMessageReceipt> {
    // A caller must match the full original submission before resolving an unknown Send.
    return requestJson(
      this.url(`/${encodeURIComponent(sessionId)}/message-submissions`),
      "POST",
      submission,
    );
  }

  getMessageReceipt(
    sessionId: string,
    submissionId: string,
    signal?: AbortSignal,
  ): Promise<UserMessageReceipt | null> {
    const path = `/${encodeURIComponent(sessionId)}/message-submissions/${encodeURIComponent(submissionId)}`;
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
  ): Promise<StopReceipt> {
    const path = `/${encodeURIComponent(sessionId)}/executions/${encodeURIComponent(executionId)}/stop`;
    return requestJson(this.url(path), "POST", { expectedAction });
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
