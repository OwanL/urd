import type { ComponentChildren } from "preact";
import { useCallback, useLayoutEffect, useMemo, useRef, useState } from "preact/hooks";
import { MessageEditingContext, InlineMessageEditor } from "./message-editing/EditableMessage.tsx";
import type { MessageEditing } from "./message-editing/MessageEditing.ts";
import { Composer } from "./composer/Composer.tsx";
import { SubagentProviderControl } from "./composer/SubagentProviderControl.tsx";
import { SessionIndicators } from "./composer/SessionIndicators.tsx";
import { usePromptCache } from "./composer/usePromptCache.ts";
import { sameContextModel, type LlmSelection } from "../providers/LlmSelection.ts";
import type { SessionClient } from "../sessions/SessionClient.ts";
import type { SessionSnapshot } from "../sessions/SessionSnapshot.ts";
import type { StartOperation } from "../sessions/inputs/StartOperation.ts";
import { newUuid } from "../Uuid.ts";
import { preferenceSaveBlocks } from "../preferences/usePreferences.ts";
import type { PreferencesState } from "../preferences/usePreferences.ts";
import type { ProviderClient } from "../providers/ProviderClient.ts";
import type { ProviderHealth } from "../providers/ProviderHealth.ts";
import { providerWaitRows } from "./ProviderWaitPresentation.ts";
import { PendingInputQueue } from "./PendingInputQueue.tsx";
import { usePromptQueue } from "./usePromptQueue.ts";
import { canEnqueuePrompt, deriveChatStatus, rateLimitRetryTime } from "./ChatStatus.ts";
import { ChatStatusDisplay } from "./ChatStatusDisplay.tsx";
import { WarningRow } from "../controls/WarningRow.tsx";
import { EmptyChatOverview } from "./EmptyChatOverview.tsx";
import type { ResponseStatusContext } from "./prepass/PrepassRows.tsx";
import { uniqueModelNames } from "./prepass/PrepassPresentation.ts";
import { usePreparationDisclosure } from "./prepass/usePreparationDisclosure.ts";
import { compactionBlocksSend, compactionStatus } from "./ChatCommands.ts";
import type { ChatCommands, ChatResumeState, ChatStopState } from "./ChatCommands.ts";
import {
  capturePromptDraft,
  isRunningManualCompaction,
  type ChatState,
  type PromptDraft,
} from "./ChatState.ts";
import type { ModelOptionsState } from "../providers/models/useModelOptions.ts";
import { selectModelOption } from "../providers/models/ModelOptions.ts";
import {
  preferredReasoningEffort,
  reasoningEffortOptions,
} from "../providers/models/ReasoningEfforts.ts";
import type { UserImage } from "../sessions/transcript/Messages.ts";
import { DraftImagePreviews } from "./user-images/DraftImagePreviews.tsx";
import {
  imageLimitError,
  imageModelError,
  maxUserImages,
  pasteTarget,
  pastedImages,
} from "./user-images/ImagePaste.ts";
import { useImageUploads } from "./user-images/useImageUploads.ts";
import { UserQuestions } from "./ask-user/UserQuestions.tsx";
import { BrowserViewer } from "./browser/BrowserViewer.tsx";
import { useTranscriptPane } from "./transcript/useTranscriptPane.ts";
import type { TranscriptSync } from "../sessions/transcript/TranscriptSync.ts";
import { TranscriptViewport } from "./transcript/TranscriptViewport.tsx";
import type { RenderPrepass } from "./transcript/RenderPrepass.ts";
import { PendingTranscript } from "./transcript/PendingTranscript.tsx";
import "./chat.css";

interface DeferredPrompt {
  operationId: string;
  draft: PromptDraft;
  selection: LlmSelection;
  uploading: readonly string[];
  snapshot: SessionSnapshot;
}

interface ChatProps {
  client: SessionClient;
  providerClient: ProviderClient;
  sessionId: string;
  active?: boolean;
  onComposerMount?(id: string, input: HTMLTextAreaElement | null): void;
  pasteEnabled: boolean;
  onDraftWorkPendingChange(id: string, pending: boolean): void;
  sync: TranscriptSync;
  staging?: boolean;
  held?: boolean;
  transcriptPaused?: boolean;
  onTranscriptReady?(sessionId: string): void;
  onTranscriptSend?(sessionId: string): void;
  onTranscriptNavigate?(): boolean;
  chat: ChatState;
  defaultSelection: LlmSelection | null;
  commands: ChatCommands;
  messageEditing: MessageEditing;
  stop: ChatStopState | undefined;
  resuming: ChatResumeState | undefined;
  checking: boolean;
  checkingContinuation: boolean;
  models: ModelOptionsState;
  preferences: PreferencesState;
  connected: boolean;
  unavailable: boolean;
  closing: boolean;
  providerHealth: readonly ProviderHealth[];
  canPersist: boolean;
  refresh: number;
  browserRefresh: number;
  questionsNotice: string | null;
  provisioning: string | null;
  onRefresh(): void;
  onSetUpProvider(): void;
  onChooseModels(): void;
  editDraft(id: string, text: string): boolean;
  appendDraftImage(id: string, image: UserImage): boolean;
  removeDraftImage(id: string, imageId: string): boolean;
  selectModel(id: string, selection: LlmSelection): boolean;
}

export function Chat({
  client,
  providerClient,
  sessionId,
  active = true,
  onComposerMount,
  pasteEnabled,
  onDraftWorkPendingChange,
  sync,
  staging = false,
  held = false,
  transcriptPaused = false,
  onTranscriptReady,
  onTranscriptSend,
  onTranscriptNavigate,
  chat,
  defaultSelection,
  commands,
  messageEditing,
  stop,
  resuming,
  checking,
  checkingContinuation,
  models,
  preferences,
  connected,
  unavailable,
  closing,
  providerHealth,
  canPersist,
  refresh,
  browserRefresh,
  questionsNotice,
  provisioning,
  onRefresh,
  onSetUpProvider,
  onChooseModels,
  editDraft,
  appendDraftImage,
  removeDraftImage,
  selectModel,
}: ChatProps) {
  const ready = connected && !unavailable && !closing;
  const savingSubagentProviders = commands.status.savingSubagentProviders.has(sessionId);
  const executionSettingsSaving =
    savingSubagentProviders || preferenceSaveBlocks(preferences.pendingFor, "execute");
  const subagentProviderError = commands.status.subagentProviderError;
  const observeSnapshot = useCallback(
    (snapshot: SessionSnapshot, knownWhenRead: string | null, readOrder?: number) =>
      commands.observeSnapshot(snapshot, knownWhenRead, readOrder),
    [commands],
  );
  const {
    view: live,
    incoming,
    ...pane
  } = useTranscriptPane(sync, sessionId, staging, onTranscriptReady);
  const visible = !transcriptPaused;
  const confirmed = ready && visible && live.sessionFacts === "confirmed" ? live.ready : null;
  const heldFacts =
    ready &&
    visible &&
    active &&
    held &&
    live.sessionFacts === "held" &&
    live.ready?.snapshot?.sessionId === sessionId
      ? live.ready
      : null;
  const facts = confirmed ?? heldFacts;
  // Observe only current applied data. Queueing can also use same-chat facts held during a handoff.
  const observed = live.current ? confirmed : null;
  const notice = facts?.snapshotNotice ?? null;
  const questionCursor = facts?.questionsNotice ?? questionsNotice;
  const refreshSession = () => {
    onRefresh();
    sync.refresh(sessionId);
  };
  const acceptSnapshot = () => sync.refresh(sessionId);
  const appliedSnapshot = observed?.snapshot;
  const appliedSnapshotOrder = observed?.snapshotOrder;
  const snapshot = appliedSnapshot ?? heldFacts?.snapshot ?? null;
  const indicatorSnapshot = facts?.snapshot ?? null;
  const queue = usePromptQueue(
    client,
    sessionId,
    active ? (observed?.promptQueueNotice ?? observed?.snapshotNotice ?? null) : null,
  );
  const [checkingPrompt, setCheckingPrompt] = useState(false);
  useLayoutEffect(() => {
    if (appliedSnapshot) observeSnapshot(appliedSnapshot, null, appliedSnapshotOrder);
  }, [appliedSnapshot, appliedSnapshotOrder, observeSnapshot]);
  const [browserRequest, setBrowserRequest] = useState<{
    ownerId: string;
    sequence: number;
  } | null>(null);
  const [browserOwners, setBrowserOwners] = useState<readonly string[]>([]);
  const [workingDirectoryLocked, setWorkingDirectoryLocked] = useState(false);
  const [workingDirectoryNotice, setWorkingDirectoryNotice] = useState<string | null>(null);
  const workingDirectoryGate = useRef(false);
  const composerInput = useRef<HTMLTextAreaElement>(null);
  useLayoutEffect(() => {
    if (active) onComposerMount?.(sessionId, composerInput.current);
  }, [active, onComposerMount, sessionId]);
  const questionPanel = useRef<HTMLElement>(null);
  const questionTray = useRef<HTMLDivElement>(null);
  const [hasQuestion, setHasQuestion] = useState(false);
  const panel = useRef<HTMLElement>(null);
  const editTarget = chat.messageEdit?.target ?? null;
  const composerUploads = useImageUploads(sessionId, sessionId, chat.draftImages, (image) =>
    appendDraftImage(sessionId, image),
  );
  const editUploads = useImageUploads(
    sessionId,
    editTarget,
    chat.messageEdit?.images ?? [],
    (image, target) => (target ? messageEditing.appendImage(sessionId, target, image) : false),
  );
  const uploadsPending = composerUploads.images.length > 0 || editUploads.images.length > 0;
  const readPaste = useRef<(event: ClipboardEvent) => void>(() => {});
  readPaste.current = (event) => {
    if (event.defaultPrevented || !canPersist || closing || unavailable || panel.current?.hidden)
      return;
    const input = composerInput.current;
    const target = pasteTarget(event.composedPath(), input);
    if (target === "other") return;
    if (
      target instanceof HTMLTextAreaElement &&
      (!panel.current?.contains(target) || chat.messageEdit?.status !== "editing")
    )
      return;
    const images = pastedImages(event.clipboardData);
    if (!images.length) return;
    event.preventDefault();
    if (target instanceof HTMLTextAreaElement) {
      editUploads.paste(images, chat.messageEdit?.images ?? []);
    } else {
      if (document.activeElement !== input) input?.focus({ preventScroll: true });
      composerUploads.paste(images, chat.draftImages);
    }
  };
  useLayoutEffect(() => {
    if (!active || !pasteEnabled) return;
    const paste = (event: ClipboardEvent) => readPaste.current(event);
    window.addEventListener("paste", paste);
    return () => window.removeEventListener("paste", paste);
  }, [active, pasteEnabled]);
  const updateWorkingDirectoryGate = useCallback((locked: boolean, message: string | null) => {
    workingDirectoryGate.current = locked;
    setWorkingDirectoryLocked(locked);
    setWorkingDirectoryNotice(message);
  }, []);
  // Workspace passes handler props as fresh closures on every render, and they reach
  // response-status contexts inside the transcript; routing through the latest ref
  // keeps those context objects reference-stable across draft-only updates.
  const chooseModelsRef = useRef(onChooseModels);
  chooseModelsRef.current = onChooseModels;
  const chooseModels = useCallback(() => chooseModelsRef.current(), []);
  const pendingInputRemoval = commands.hasPendingInputRemoval(sessionId);
  const compaction = commands.status.compactions[sessionId];
  const compactionPending =
    compaction?.phase === "starting" || (compaction?.phase === "observing" && !compaction.queued);
  const currentCompactionStatus = compactionStatus(indicatorSnapshot, compaction);
  const disclosure = usePreparationDisclosure();
  const statusContext: ResponseStatusContext = useMemo(
    () => ({
      client,
      sessionId,
      modelNames: uniqueModelNames(
        models.options.map((option) => ({
          modelId: option.selection.modelId,
          modelLabel: option.modelLabel,
        })),
      ),
      visible: visible && notice !== null,
      disclosure,
      onChooseModels: chooseModels,
    }),
    [client, sessionId, models.options, visible, notice, disclosure, chooseModels],
  );
  const statusFor = (snapshot: SessionSnapshot | null) =>
    deriveChatStatus(
      chat,
      snapshot,
      stop,
      ready,
      canPersist,
      pendingInputRemoval || compactionBlocksSend(snapshot, compaction),
      defaultSelection,
      models.availableProviderIds,
    );
  const state = statusFor(snapshot);
  const indicatorState = indicatorSnapshot === snapshot ? state : statusFor(indicatorSnapshot);
  const usageBusy = indicatorState.active || chat.pending?.status === "sending";
  const usageRefresh = `${refresh}:${usageBusy ? "" : (notice ?? "")}`;
  const promptCache = usePromptCache(
    sessionId,
    active && visible && indicatorSnapshot?.sessionId === sessionId,
    `${usageRefresh}:${indicatorSnapshot?.historyRevision ?? ""}`,
  );
  const offerCompact = Boolean(
    active &&
    visible &&
    ready &&
    notice !== null &&
    indicatorSnapshot?.canCompact === true &&
    (!compaction || compaction.phase === "settled") &&
    canPersist &&
    indicatorState.selection &&
    !chat.pending &&
    !chat.pendingPrompt &&
    !chat.pendingContinuation &&
    !chat.messageEdit &&
    !pendingInputRemoval &&
    !indicatorSnapshot.admissionFenced &&
    !indicatorSnapshot.stopRequested &&
    !stop &&
    !workingDirectoryLocked &&
    !executionSettingsSaving,
  );
  const offerCancel = Boolean(
    ready && indicatorSnapshot && !(compaction?.phase === "observing" && compaction.cancelling),
  );
  const showWorkingDirectory = Boolean(
    snapshot?.canChangeWorkingDirectory === true &&
    snapshot.unsettledExecutionId === null &&
    !chat.pending &&
    !chat.pendingContinuation &&
    !chat.knownExecutionId &&
    !pendingInputRemoval &&
    !compactionPending,
  );
  const manualCompaction = indicatorState.active && isRunningManualCompaction(indicatorSnapshot);
  const queuedSelection = manualCompaction
    ? (queue.list?.entries[0]?.submission.llmSelection ?? chat.pendingPrompt?.original.llmSelection)
    : null;
  const selection = queuedSelection ?? state.selection;
  const selectionLocked = state.selectionLocked || Boolean(queuedSelection);
  const contextSelection =
    indicatorState.active && isRunningManualCompaction(indicatorSnapshot)
      ? (indicatorSnapshot?.latestLlmSelection ?? null)
      : indicatorState.selection;
  const hasComposerImages = chat.draftImages.length > 0 || composerUploads.images.length > 0;
  const imageBlocked = hasComposerImages && selection?.supportsImages === false;
  const tooManyImages = chat.draftImages.length > maxUserImages;
  const [deferredPrompt, showDeferredPrompt] = useState<DeferredPrompt | null>(null);
  const deferredIntent = useRef<DeferredPrompt | null>(null);
  const setDeferredPrompt = useCallback((next: DeferredPrompt | null) => {
    deferredIntent.current = next;
    showDeferredPrompt(next);
  }, []);
  const queueStart = chat.queueStart;
  const queueInterruptId =
    commands.status.queueHolds[sessionId]?.interruptId ?? indicatorSnapshot?.promptQueueInterruptId;
  const queueCheckpoint = indicatorSnapshot?.unsettledExecutionId ? null : queueInterruptId;
  // A captured prompt can finish waiting even if the user switches to another tab.
  const draftWorkPending = uploadsPending || deferredPrompt !== null;
  useLayoutEffect(() => {
    if (!draftWorkPending) return;
    onDraftWorkPendingChange(sessionId, true);
    return () => onDraftWorkPendingChange(sessionId, false);
  }, [sessionId, draftWorkPending, onDraftWorkPendingChange]);
  const [deferredError, setDeferredError] = useState<string | null>(null);
  const uploading = composerUploads.images.map(({ id }) => id);
  const promptDraft = capturePromptDraft(chat, uploading);
  const waitingToQueue =
    workingDirectoryLocked || executionSettingsSaving || composerUploads.images.length > 0;
  const canQueue = Boolean(
    active &&
    ready &&
    snapshot &&
    canPersist &&
    !deferredPrompt &&
    !state.selectedProviderUnavailable &&
    canEnqueuePrompt(chat, snapshot, selection, promptDraft, true),
  );
  // A submission starting idle work should not make its own acknowledgement say Queueing.
  const queueModeWithoutStart = Boolean(
    indicatorSnapshot?.unsettledExecutionId ||
    indicatorSnapshot?.admissionFenced ||
    indicatorState.executionStatus === "accepted" ||
    chat.pending ||
    (chat.pendingPrompt?.status === "sending" && canQueue) ||
    chat.pendingContinuation ||
    compactionPending ||
    waitingToQueue ||
    deferredPrompt ||
    queueInterruptId ||
    queue.list?.held ||
    queue.list?.entries.length,
  );
  const queueMode = queueModeWithoutStart || Boolean(queueStart);
  const paused = state.executionStatus === "paused";
  const composerSelection = state.selectedProviderUnavailable && !paused ? null : selection;
  const watching = active && visible && ready && notice !== null;
  const executionPaused = indicatorState.executionStatus === "paused";
  const retrying =
    watching &&
    (indicatorState.executionStatus === "running" ||
      indicatorState.executionStatus === "compacting");
  const providerWait =
    retrying || (watching && executionPaused)
      ? providerWaitRows(providerHealth, sessionId, Date.now())
      : [];
  // A confirmed same-session board remains valid for execution presentation and the
  // execution-fenced Stop command while its replacement viewport is being applied.
  const startingTarget = Boolean(
    indicatorSnapshot &&
    !indicatorSnapshot.unsettledExecutionId &&
    !indicatorSnapshot.admissionFenced &&
    !indicatorSnapshot.requiresRecovery &&
    chat.knownExecutionId &&
    indicatorSnapshot.lastSettlement?.executionId !== chat.knownExecutionId &&
    (indicatorState.executionStatus === "accepted" ||
      (stop?.pending && stop.executionId === chat.knownExecutionId) ||
      resuming?.executionId === chat.knownExecutionId),
  );
  const stopSnapshot =
    startingTarget && indicatorSnapshot && chat.knownExecutionId
      ? {
          ...indicatorSnapshot,
          unsettledExecutionId: chat.knownExecutionId,
          stopAction: "interrupt" as const,
        }
      : indicatorSnapshot;
  const resumeOperationId =
    (resuming && resuming.executionId === stopSnapshot?.unsettledExecutionId
      ? resuming.operationId
      : null) ??
    indicatorSnapshot?.pendingResumeOperationId ??
    null;
  const resumeSuperseded = Boolean(
    resumeOperationId && stop?.pending && stop.expectedResumeOperationId === resumeOperationId,
  );
  const pendingResumeOperationId = resumeSuperseded ? null : resumeOperationId;
  const interruptIntent = Boolean(
    stop?.pending &&
    stop.action === "interrupt" &&
    stop.executionId === stopSnapshot?.unsettledExecutionId,
  );
  const resumeCheckpoint = Boolean(
    !pendingResumeOperationId &&
    (queueCheckpoint ||
      interruptIntent ||
      (executionPaused && indicatorSnapshot?.stopAction !== "interrupt") ||
      (indicatorSnapshot?.interruptId && indicatorSnapshot.canContinue)),
  );
  const reportedResume =
    resuming ?? (pendingResumeOperationId ? { operationId: pendingResumeOperationId } : null);
  const queueResumeId = indicatorSnapshot?.promptQueueResumeOperationId;
  const startCandidate: StartOperation | undefined = reportedResume
    ? { kind: "continuation", operationId: reportedResume.operationId }
    : chat.pendingContinuation
      ? { kind: "continuation", operationId: chat.pendingContinuation.original.operationId }
      : chat.pending
        ? { kind: "message", operationId: chat.pending.original.submissionId }
        : (queueStart ??
          (queueResumeId
            ? { kind: "queueResume", operationId: queueResumeId }
            : !indicatorSnapshot?.unsettledExecutionId && !queueCheckpoint && chat.pendingPrompt
              ? { kind: "queue", operationId: chat.pendingPrompt.original.submissionId }
              : undefined));
  const startInterrupt = commands.status.startInterrupts[sessionId];
  const explicitStart =
    startInterrupt?.confirmed &&
    startInterrupt.start.kind === startCandidate?.kind &&
    startInterrupt.start.operationId === startCandidate.operationId
      ? undefined
      : startCandidate;
  const executionCanStop = Boolean(
    ready &&
    stopSnapshot &&
    !stopSnapshot.requiresRecovery &&
    (pendingResumeOperationId ||
      (stopSnapshot.stopAction === "interrupt" && !indicatorState.stopId)),
  );
  const deferredStop =
    !explicitStart && !executionCanStop && !resumeCheckpoint ? deferredPrompt : null;
  const startInterruptKey = explicitStart
    ? `${explicitStart.kind}/${explicitStart.operationId}`
    : deferredStop?.operationId;
  const canStop = explicitStart
    ? commands.canInterruptStart(sessionId, explicitStart)
    : Boolean(deferredStop || executionCanStop);
  const stopRun = () => {
    if (explicitStart) {
      void commands.interruptStart(sessionId, explicitStart).then(() => queue.refresh());
      return;
    }
    if (deferredStop && deferredIntent.current === deferredStop) {
      setDeferredPrompt(null);
      return;
    }
    if (stopSnapshot && executionCanStop)
      void commands.stop(
        sessionId,
        stopSnapshot,
        pendingResumeOperationId ? undefined : indicatorState.stopId,
      );
  };
  const canResume = Boolean(
    !explicitStart &&
    (state.canContinue || (!unavailable && !closing && queueCheckpoint)) &&
    !pendingResumeOperationId &&
    !workingDirectoryLocked &&
    !executionSettingsSaving &&
    !deferredPrompt,
  );
  const resumePaused =
    executionPaused &&
    canResume &&
    (hasComposerImages || chat.draft.trim() || indicatorSnapshot?.stopAction === "interrupt")
      ? () => {
          composerInput.current?.focus({ preventScroll: true });
          if (!workingDirectoryGate.current && snapshot)
            void commands.continueSession(sessionId, snapshot, state.canContinue, defaultSelection);
        }
      : undefined;
  const refreshQueue = queue.refresh;
  const postPrompt = useCallback(
    (
      draft: PromptDraft,
      selected: LlmSelection,
      current: SessionSnapshot,
      onJournaled?: () => void,
    ) => {
      void commands
        .enqueuePrompt(
          sessionId,
          current,
          selected,
          () => {
            onJournaled?.();
            if (!onJournaled || active) onTranscriptSend?.(sessionId);
          },
          draft,
        )
        .then(() => refreshQueue());
    },
    [commands, sessionId, active, onTranscriptSend, refreshQueue],
  );
  useLayoutEffect(() => {
    if (
      !deferredPrompt ||
      deferredIntent.current !== deferredPrompt ||
      !ready ||
      chat.pendingPrompt ||
      executionSettingsSaving ||
      workingDirectoryLocked ||
      workingDirectoryGate.current ||
      !canPersist ||
      chat.messageEdit ||
      snapshot?.requiresRecovery
    )
      return;
    const uploaded = new Set(chat.draftImages.map(({ imageId }) => imageId));
    const missing = deferredPrompt.uploading.filter((id) => !uploaded.has(id));
    if (missing.some((id) => !composerUploads.images.some((image) => image.id === id))) {
      setDeferredPrompt(null);
      setDeferredError("A selected image was removed. Queue the draft again when it’s ready.");
    } else if (!missing.length) {
      // A hidden chat may no longer be watched; the server admits queued work against its current history.
      postPrompt(
        deferredPrompt.draft,
        deferredPrompt.selection,
        snapshot ?? deferredPrompt.snapshot,
        () => {
          if (deferredIntent.current === deferredPrompt) setDeferredPrompt(null);
        },
      );
    }
  }, [
    deferredPrompt,
    ready,
    snapshot,
    chat.pendingPrompt,
    executionSettingsSaving,
    workingDirectoryLocked,
    canPersist,
    chat.messageEdit,
    chat.draftImages,
    composerUploads.images,
    postPrompt,
    setDeferredPrompt,
  ]);
  const modelKey = composerSelection
    ? `${composerSelection.connection.id}/${composerSelection.modelId}`
    : null;
  const modelOption = models.options.find(({ key }) => key === modelKey);
  // A catalog refresh cannot give a frozen selection capabilities from a different API.
  const catalogEfforts =
    modelOption && sameContextModel(selection, modelOption.selection)
      ? modelOption.reasoningEfforts
      : undefined;
  const copilot = selection?.connection.route === "gitHubCopilot";
  const reasoningOptions = state.selectedProviderUnavailable
    ? []
    : (catalogEfforts ?? (copilot ? [] : reasoningEffortOptions));
  const reasoningEffort = preferredReasoningEffort(reasoningOptions, selection?.reasoningEffort);
  const error = chat.error || stop?.error || startInterrupt?.error;
  const canEdit = Boolean(
    ready &&
    canPersist &&
    snapshot &&
    !snapshot.admissionFenced &&
    !chat.pending &&
    !chat.pendingPrompt &&
    !chat.pendingContinuation &&
    !pendingInputRemoval &&
    !compactionPending,
  );
  const editingContext = useMemo(
    () => ({
      controller: messageEditing,
      sessionId,
      draft: chat.messageEdit,
      uploads: editUploads,
      active,
      selection,
      canEdit,
    }),
    [messageEditing, sessionId, chat.messageEdit, editUploads, active, selection, canEdit],
  );
  function choose(next: LlmSelection) {
    if (!selectionLocked) selectModel(sessionId, next);
  }

  const renderPrepass: RenderPrepass | undefined =
    snapshot &&
    (snapshot.pendingResponse || snapshot.pendingInputs.some((input) => input.isClaimed))
      ? (entries, viewport) => (
          <PendingTranscript
            snapshot={snapshot}
            entries={entries}
            viewport={viewport}
            context={statusContext}
          />
        )
      : undefined;
  const renderEmptyState = () =>
    unavailable ? (
      <p>Session unavailable on this server.</p>
    ) : (showWorkingDirectory || workingDirectoryLocked) && snapshot ? (
      <EmptyChatOverview
        client={client}
        sessionId={sessionId}
        snapshot={snapshot}
        preferences={preferences}
        ready={ready}
        onGateChange={updateWorkingDirectoryGate}
        onSnapshot={acceptSnapshot}
        onRefresh={refreshSession}
        active={active}
        visible={visible}
        refresh={refresh}
      />
    ) : null;
  const renderPendingStatus = () => (
    <>
      <PendingInputQueue
        client={client}
        sessionId={sessionId}
        snapshot={snapshot}
        commands={commands}
        queue={queue}
        ready={Boolean(observed)}
      />
      {(deferredPrompt || deferredError) && (
        <div class="chat-status" role="status">
          {deferredError && <span class="inline-error">{deferredError}</span>}
          {deferredPrompt && (
            <>
              Waiting to queue…{" "}
              <button type="button" onClick={() => setDeferredPrompt(null)}>
                Cancel
              </button>
            </>
          )}
        </div>
      )}
      {(chat.pendingPrompt?.status === "uncertain" || chat.promptQueueError) && (
        <div class="chat-status" role="status">
          {chat.pendingPrompt?.status === "uncertain" && (
            <WarningRow>Queue submission uncertain.</WarningRow>
          )}
          {chat.promptQueueError && <span class="inline-error">{chat.promptQueueError} </span>}
          {chat.pendingPrompt?.status === "uncertain" && (
            <>
              <button
                type="button"
                disabled={!observed || checkingPrompt}
                onClick={() => {
                  setCheckingPrompt(true);
                  void commands
                    .checkPromptQueueReceipt(sessionId)
                    .then(queue.refresh)
                    .finally(() => setCheckingPrompt(false));
                }}
              >
                {checkingPrompt ? "Checking queue receipt…" : "Check queue receipt"}
              </button>
              <button
                type="button"
                disabled={!observed || checkingPrompt || !canPersist || executionSettingsSaving}
                onClick={() => {
                  void commands.retryEnqueuePrompt(sessionId).then(queue.refresh);
                }}
              >
                Retry original prompt
              </button>
            </>
          )}
        </div>
      )}
      <ChatStatusDisplay
        error={error}
        workingDirectoryNotice={workingDirectoryNotice}
        showWorkingDirectory={showWorkingDirectory}
        workingDirectoryLocked={workingDirectoryLocked}
        onRefresh={refreshSession}
        provisioning={provisioning}
        state={{ ...state, executionStatus: indicatorState.executionStatus }}
        settlementError={indicatorSnapshot?.lastSettlement?.error}
        providerWait={providerWait}
        providerResponseWarning={Boolean(indicatorSnapshot?.providerResponseWarning)}
        pauses={executionPaused ? (indicatorSnapshot?.pauses ?? []) : []}
        onResumePaused={resumePaused}
        interruptPending={
          interruptIntent ||
          Boolean(indicatorSnapshot?.stopRequested && indicatorSnapshot.interruptId)
        }
        interruptConfirmed={Boolean(
          interruptIntent ? stop?.interruptId : indicatorSnapshot?.interruptId,
        )}
        rateLimitRetryTime={
          retrying
            ? rateLimitRetryTime(
                indicatorState.executionStatus,
                indicatorSnapshot?.rateLimitRetryAt,
              )
            : null
        }
        continuationStatus={chat.pendingContinuation?.status ?? null}
        editStatus={
          chat.messageEdit?.submission
            ? { status: chat.messageEdit.status, error: chat.messageEdit.error }
            : null
        }
        checking={checking}
        checkingContinuation={checkingContinuation}
        canPersist={canPersist}
        executionSettingsSaving={executionSettingsSaving}
        onCheckReceipt={() => void commands.checkReceipt(sessionId)}
        onRetrySubmission={() => void commands.retryOriginalSubmission(sessionId)}
        onCheckContinuation={() => void commands.checkContinuationReceipt(sessionId)}
        onRetryContinuation={() => void commands.retryOriginalContinuation(sessionId)}
        onCheckEdit={() => void messageEditing.reconcile(sessionId)}
        onRetryEdit={() => void messageEditing.reconcile(sessionId, true)}
      />
    </>
  );

  const renderChat = (browserLauncher: ComponentChildren) => (
    <>
      <MessageEditingContext.Provider value={editingContext}>
        {(active || staging) && !transcriptPaused && (
          <TranscriptViewport
            key={live.invalidation}
            client={client}
            sessionId={sessionId}
            window={incoming?.window ?? null}
            target={incoming?.target ?? { kind: "tail" }}
            position={live.position}
            active={active}
            seekingLatest={live.seekingLatest}
            drafts={live.ready?.drafts}
            stagedDrafts={incoming?.drafts}
            {...pane}
            beforeNavigate={onTranscriptNavigate}
            responseStatusContext={statusContext}
            emptyState={renderEmptyState()}
            renderPrepass={renderPrepass}
            bottomDock={questionTray}
            notice={
              active && (
                <>
                  {live.error && (
                    <div class="chat-status" role="alert">
                      {live.error}{" "}
                      {(!live.projection || live.projection.retryable) && (
                        <button type="button" onClick={() => sync.retry(sessionId)}>
                          Retry
                        </button>
                      )}
                    </div>
                  )}
                  {live.projection && live.ready?.window && (
                    <div class="chat-status" role="status">
                      Showing last known transcript.
                    </div>
                  )}
                </>
              )
            }
          >
            {renderPendingStatus()}
          </TranscriptViewport>
        )}
      </MessageEditingContext.Provider>
      {chat.messageEdit &&
        snapshot &&
        chat.messageEdit.target.historyRevision !== snapshot.historyRevision &&
        !chat.messageEdit.submission && (
          <InlineMessageEditor
            context={editingContext}
            draft={chat.messageEdit}
            onCancel={() => messageEditing.cancel(sessionId)}
          />
        )}
      {active && (
        <UserQuestions
          client={client}
          sessionId={sessionId}
          connected={ready}
          notice={questionCursor}
          browserOwners={browserOwners}
          panelRef={questionPanel}
          trayRef={questionTray}
          onQuestionAvailability={setHasQuestion}
          onOpenBrowser={(ownerId) =>
            setBrowserRequest((previous) => ({ ownerId, sequence: (previous?.sequence ?? 0) + 1 }))
          }
        />
      )}
      <Composer
        browserLauncher={browserLauncher}
        input={composerInput}
        subagentProviders={
          active && (
            <SubagentProviderControl
              sessionId={sessionId}
              sessionClient={client}
              providerClient={providerClient}
              ready={ready}
              saving={savingSubagentProviders}
              saveError={
                subagentProviderError?.sessionId === sessionId
                  ? subagentProviderError.message
                  : null
              }
              onSave={(ids) => commands.saveSubagentProviders(sessionId, ids)}
            />
          )
        }
        indicators={
          <SessionIndicators
            contextUsage={
              sameContextModel(contextSelection, indicatorSnapshot?.latestLlmSelection ?? null)
                ? (indicatorSnapshot?.contextUsage ?? null)
                : null
            }
            contextWindow={contextSelection?.contextWindow ?? null}
            compaction={{
              offerCompact,
              offerCancel,
              status: currentCompactionStatus,
              message: compaction && "message" in compaction ? compaction.message : null,
              unavailableReason: indicatorSnapshot?.compactionUnavailableReason ?? null,
              onCheck: compaction?.phase === "uncertain" && ready ? refreshSession : undefined,
              onCancel:
                snapshot && offerCancel
                  ? () => void commands.cancelCompaction(sessionId, snapshot)
                  : undefined,
              onCompact:
                snapshot && offerCompact
                  ? () => {
                      if (!workingDirectoryGate.current)
                        void commands.compact(sessionId, snapshot, true, defaultSelection);
                    }
                  : undefined,
            }}
            workingTime={indicatorSnapshot?.workingTime ?? null}
            agentTimeClient={client}
            active={active && visible && notice !== null}
            fenced={indicatorSnapshot?.admissionFenced ?? true}
            sessionId={sessionId}
            usageActive={active && visible}
            usageBusy={usageBusy}
            usageRefresh={usageRefresh}
            pushedUsage={facts?.metrics ?? null}
            promptCache={promptCache}
          />
        }
        text={chat.draft}
        submissionNotice={
          chat.pendingPrompt?.status === "sending"
            ? queueModeWithoutStart ||
              (queueStart && queueStart.operationId !== chat.pendingPrompt.original.submissionId)
              ? "Queueing…"
              : "Sending…"
            : chat.pending?.status === "sending"
              ? "Sending…"
              : null
        }
        hasImages={hasComposerImages}
        imagePreviews={
          <DraftImagePreviews
            sessionId={sessionId}
            images={chat.draftImages}
            uploads={composerUploads}
            input={composerInput}
            onRemove={(imageId) => removeDraftImage(sessionId, imageId)}
            modelError={tooManyImages ? imageLimitError : imageBlocked ? imageModelError : null}
            paused={!active}
          />
        }
        onTextChange={(text) => {
          editDraft(sessionId, text);
        }}
        models={models.options}
        modelKey={modelKey}
        modelLabel={modelOption?.modelLabel ?? composerSelection?.modelId ?? "Select model"}
        onModelChange={(key) => {
          const option = models.options.find((model) => model.key === key);
          if (option) choose(selectModelOption(option, selection?.reasoningEffort));
        }}
        reasoningEffort={reasoningEffort}
        reasoningOptions={reasoningOptions}
        onReasoningChange={(effort) => {
          if (selection) choose({ ...selection, reasoningEffort: effort });
        }}
        selectionLocked={selectionLocked}
        configurationPending={executionSettingsSaving}
        canSend={canQueue}
        canContinue={canResume}
        continuationAvailable={state.continuationAvailable}
        resumeCheckpoint={resumeCheckpoint}
        pendingResumeOperationId={pendingResumeOperationId}
        activeResumeOperationId={indicatorSnapshot?.activeResumeOperationId ?? null}
        interruptId={stop?.interruptId ?? indicatorSnapshot?.interruptId ?? queueCheckpoint ?? null}
        working={
          Boolean(startingTarget || indicatorSnapshot?.unsettledExecutionId) &&
          (!executionPaused || indicatorSnapshot?.stopAction === "interrupt")
        }
        manualCompaction={manualCompaction}
        queueDraft={queueMode}
        stopping={indicatorState.executionStatus === "stopping"}
        canStop={canStop}
        startInterruptKey={startInterruptKey}
        executionId={indicatorSnapshot?.unsettledExecutionId ?? chat.knownExecutionId}
        activityEnabled={active}
        activityClient={ready ? client : null}
        activitySessionId={sessionId}
        starting={
          Boolean(startInterruptKey) ||
          (!startingTarget && indicatorState.executionStatus === "accepted")
        }
        backgroundWork={
          indicatorState.active &&
          indicatorSnapshot?.isWaitingForBackgroundTools === true &&
          !indicatorSnapshot.isCompacting &&
          !indicatorSnapshot.requiresRecovery
        }
        backgroundTools={ready ? (indicatorSnapshot?.backgroundTools ?? null) : null}
        onSend={() => {
          if (!canQueue || !snapshot || !selection) return;
          setDeferredError(null);
          if (
            waitingToQueue ||
            workingDirectoryGate.current ||
            composerUploads.pending() ||
            chat.pendingPrompt
          ) {
            if (!deferredIntent.current)
              setDeferredPrompt({
                operationId: newUuid(),
                draft: promptDraft,
                selection,
                uploading,
                snapshot,
              });
          } else {
            postPrompt(promptDraft, selection, snapshot);
          }
        }}
        onContinue={() => {
          if (!canResume || workingDirectoryGate.current) return;
          if (queueCheckpoint && !stopSnapshot?.interruptId && !interruptIntent) {
            void commands.resumePromptQueue(sessionId, queueCheckpoint).then(() => {
              queue.refresh();
              acceptSnapshot();
            });
            return;
          }
          if (!workingDirectoryGate.current && !composerUploads.pending() && snapshot)
            void commands.continueSession(
              sessionId,
              startingTarget && stopSnapshot ? stopSnapshot : snapshot,
              state.canContinue,
              defaultSelection,
            );
        }}
        onStop={stopRun}
        hasProviders={models.hasProviders}
        loadingModels={models.loading}
        refreshingModels={models.refreshing}
        modelsError={models.error}
        onRetryModels={models.canRetry ? () => void models.retry() : undefined}
        onSetUpProvider={onSetUpProvider}
      />
    </>
  );

  return (
    <section
      ref={panel}
      id={active ? "chat-view" : undefined}
      hidden={!active && !staging}
      inert={staging}
      data-chat-session={sessionId}
      class={staging ? "chat-view transcript-chat-candidate" : "chat-view"}
      role="tabpanel"
      aria-labelledby={`tab-${sessionId}`}
    >
      <BrowserViewer
        sessionId={sessionId}
        active={active}
        refresh={refresh}
        browserRefresh={browserRefresh}
        openRequest={browserRequest}
        onReturnToQuestion={hasQuestion ? () => questionPanel.current?.focus() : undefined}
        onOwnersChange={setBrowserOwners}
      >
        {renderChat}
      </BrowserViewer>
    </section>
  );
}
