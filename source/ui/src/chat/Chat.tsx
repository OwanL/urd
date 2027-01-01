import type { ComponentChildren } from "preact";
import { useCallback, useLayoutEffect, useMemo, useRef, useState } from "preact/hooks";
import { InlineMessageEditor } from "./message-editing/EditableMessage.tsx";
import { MessageEditingContext, useEditPreview } from "./message-editing/MessageEditingContext.ts";
import { Composer } from "./composer/Composer.tsx";
import { SubagentProviderControl } from "./composer/SubagentProviderControl.tsx";
import { SessionIndicators } from "./composer/SessionIndicators.tsx";
import { usePromptCache } from "./composer/prompt-cache/usePromptCache.ts";
import { sameContextModel, type LlmSelection } from "../providers/LlmSelection.ts";
import { composerModelPresentation } from "./composer/ComposerModelPresentation.ts";
import type { SessionClient } from "../sessions/SessionClient.ts";
import type { SessionSnapshot } from "../sessions/SessionSnapshot.ts";
import { newUuid } from "../Uuid.ts";
import { preferenceSaveBlocks } from "../preferences/usePreferences.ts";
import { useWarmProfileTools } from "../preferences/ProfileToolsLoader.tsx";
import type { PreferencesState } from "../preferences/usePreferences.ts";
import type { ProviderClient } from "../providers/ProviderClient.ts";
import type { ProviderHealth } from "../providers/ProviderHealth.ts";
import { providerWaitRows } from "./activity/ProviderWaitPresentation.ts";
import { PendingInputQueue } from "./prompt-queue/PendingInputQueue.tsx";
import { usePromptQueue } from "./prompt-queue/usePromptQueue.ts";
import { canEnqueuePrompt, deriveChatStatus, rateLimitRetryTime } from "./activity/ChatStatus.ts";
import { ChatStatusDisplay } from "./activity/ChatStatusDisplay.tsx";
import { quietPhase, runActivity } from "./activity/RunActivity.ts";
import { usesTouchInput } from "../controls/input/TouchInput.ts";
import { WarningRow } from "../controls/WarningRow.tsx";
import { EmptyChatOverview } from "./EmptyChatOverview.tsx";
import type { ResponseStatusContext } from "./prepass/PrepassRows.tsx";
import { uniqueModelNames } from "../providers/models/ModelPresentation.ts";
import { usePreparationDisclosure } from "./prepass/usePreparationDisclosure.ts";
import {
  compactionAwaitingSnapshot,
  pendingCompactionId,
  compactionStatus,
} from "./ChatCommands.ts";
import type { ChatCommands } from "./ChatCommands.ts";
import {
  capturePromptDraft,
  composerDraft,
  type ChatState,
  type PromptDraft,
} from "./ChatState.ts";
import type { ModelOptionsState } from "../providers/models/useModelOptions.ts";
import { selectModelOption } from "../providers/models/ModelOptions.ts";
import type { UserImage } from "../sessions/transcript/Messages.ts";
import { TranscriptNotice } from "../sessions/transcript/TranscriptNotice.tsx";
import { DraftImagePreviews } from "./user-images/DraftImagePreviews.tsx";
import {
  imageLimitError,
  imageModelError,
  maxUserImages,
  pasteTarget,
  pastedImages,
} from "./user-images/ImagePaste.ts";
import { useImageUploads } from "./user-images/useImageUploads.ts";
import { BrowserViewer } from "./browser/BrowserViewer.tsx";
import type { BrowserLayoutStore } from "./browser/BrowserLayout.ts";
import { useTranscriptPane } from "./transcript/viewport/useTranscriptPane.ts";
import type { TranscriptSync } from "../sessions/transcript/TranscriptSync.ts";
import { TranscriptViewport } from "./transcript/viewport/TranscriptViewport.tsx";
import type { RenderPrepass } from "./transcript/viewport/RenderPrepass.ts";
import { PendingTranscript } from "./transcript/PendingTranscript.tsx";
import "./chat.css";

interface DeferredPrompt {
  readonly operationId: string;
  readonly draft: PromptDraft;
  readonly selection: LlmSelection;
  readonly uploading: readonly string[];
  readonly snapshot: SessionSnapshot;
}

interface ChatProps {
  client: SessionClient;
  providerClient: ProviderClient;
  sessionId: string;
  tabbed?: boolean;
  active?: boolean;
  focusOnOpen: boolean;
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
  models: ModelOptionsState;
  preferences: PreferencesState;
  connected: boolean;
  providerHealth: readonly ProviderHealth[];
  canPersist: boolean;
  refresh: number;
  browserRefresh: number;
  browserLayout: BrowserLayoutStore;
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
  tabbed = true,
  active = true,
  focusOnOpen,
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
  models,
  preferences,
  connected,
  providerHealth,
  canPersist,
  refresh,
  browserRefresh,
  browserLayout,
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
  const { messageEditing } = commands;
  const operations = commands.forChat(sessionId);
  const {
    closing,
    stop,
    checkingPrompt,
    checkingEdit,
    startInterrupt,
    compaction,
    removals,
    savingSubagentProviders,
    subagentProviderError,
  } = operations;
  const ready = connected && !closing;
  const executionSettingsSaving =
    savingSubagentProviders || preferenceSaveBlocks(preferences.pendingFor, "execute");
  const {
    view: live,
    incoming,
    ...pane
  } = useTranscriptPane(sync, sessionId, staging, onTranscriptReady);
  const visible = !transcriptPaused;
  const publication = ready && visible ? live.ready : null;
  useWarmProfileTools(active && !!publication && !models.loading);
  const confirmed = live.sessionFacts === "confirmed" ? publication : null;
  const heldFacts =
    active && held && live.sessionFacts === "held" && publication?.snapshot?.sessionId === sessionId
      ? publication
      : null;
  const facts = confirmed ?? heldFacts;
  // Confirmed session facts outlive viewport seeks. Held handoff facts can still
  // support commands, but never publish observations or drive queue reads.
  const observed = live.current ? confirmed : null;
  const snapshot = observed?.snapshot ?? heldFacts?.snapshot ?? null;
  const indicatorSnapshot = facts?.snapshot ?? null;
  const notice = facts?.snapshotNotice ?? null;
  const hasNotice = notice !== null;
  const watching = active && hasNotice;
  const questionCursor = facts?.questionsNotice ?? questionsNotice;
  const refreshSession = () => {
    onRefresh();
    sync.refresh(sessionId);
  };
  const acceptSnapshot = () => sync.refresh(sessionId);
  const queue = usePromptQueue(
    client,
    sessionId,
    active ? (confirmed?.promptQueueNotice ?? confirmed?.snapshotNotice ?? null) : null,
    chat,
    live.ready?.placedInputIds ?? [],
  );
  useLayoutEffect(() => {
    if (observed?.snapshot)
      commands.observeSnapshot(observed.snapshot, null, observed.snapshotOrder);
  }, [commands, observed?.snapshot, observed?.snapshotOrder]);
  const [workingDirectoryLocked, setWorkingDirectoryLocked] = useState(false);
  const [workingDirectoryNotice, setWorkingDirectoryNotice] = useState<string | null>(null);
  const workingDirectoryGate = useRef(false);
  const composerInput = useRef<HTMLTextAreaElement>(null);
  useLayoutEffect(() => {
    if (active && focusOnOpen) composerInput.current?.focus({ preventScroll: true });
  }, [active, focusOnOpen]);
  useLayoutEffect(() => {
    if (active) onComposerMount?.(sessionId, composerInput.current);
  }, [active, onComposerMount, sessionId]);
  const questionPanel = useRef<HTMLElement>(null);
  const [hasQuestion, setHasQuestion] = useState(false);
  const panel = useRef<HTMLElement>(null);
  const editPreview = useEditPreview(
    panel,
    sessionId,
    active,
    chat.messageEdit,
    messageEditing,
    live,
  );
  const editTarget = chat.messageEdit?.target ?? null;
  const composer = composerDraft(chat);
  const composerUploads = useImageUploads(sessionId, sessionId, composer.draftImages, (image) =>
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
    if (event.defaultPrevented || !canPersist || closing || panel.current?.hidden) return;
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
      composerUploads.paste(images, composer.draftImages);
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
  const pendingInputRemoval = removals.length > 0;
  const compacting = pendingCompactionId(compaction) !== null;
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
      visible: hasNotice,
      disclosure,
      onChooseModels: chooseModels,
    }),
    [client, sessionId, models.options, hasNotice, disclosure, chooseModels],
  );
  const statusFor = (source: SessionSnapshot | null) =>
    deriveChatStatus(
      chat,
      source,
      operations,
      snapshot !== null,
      canPersist,
      pendingInputRemoval || compactionAwaitingSnapshot(source, compaction),
      defaultSelection,
      models.availableProviderIds,
      queue.list?.entries[0]?.submission.llmSelection,
    );
  const state = statusFor(indicatorSnapshot);
  const { selection, selectionLocked, run } = state;
  // On a tab revisit, paint the cached board's labels with its messages. Only
  // confirmed or held facts above can unlock actions or drive session reads.
  const cached =
    active &&
    live.sessionFacts === "unconfirmed" &&
    !live.error &&
    !live.projection &&
    publication?.snapshot?.sessionId === sessionId
      ? publication
      : null;
  const display = facts ?? cached;
  const displaySnapshot = display?.snapshot ?? null;
  const labels = displaySnapshot === indicatorSnapshot ? state : statusFor(displaySnapshot);
  const { contextSelection } = labels;
  const usageBusy = run.active || chat.pending?.status === "sending";
  const usageRefresh = `${refresh}:${usageBusy ? "" : (notice ?? "")}`;
  const promptCache = usePromptCache(
    sessionId,
    active && indicatorSnapshot?.sessionId === sessionId,
    `${usageRefresh}:${indicatorSnapshot?.historyRevision ?? ""}`,
  );
  const submissionPending = Boolean(chat.pending || chat.pendingContinuation);
  const canChangeHistory =
    canPersist &&
    !submissionPending &&
    !chat.pendingPrompt &&
    !pendingInputRemoval &&
    !indicatorSnapshot?.admissionFenced;
  const offerCompact = Boolean(
    watching &&
    canChangeHistory &&
    indicatorSnapshot?.canCompact === true &&
    (!compaction || compaction.phase === "settled") &&
    selection &&
    !chat.messageEdit &&
    !indicatorSnapshot.stopRequested &&
    !stop &&
    !workingDirectoryLocked &&
    !executionSettingsSaving,
  );
  const offerCancel = Boolean(
    indicatorSnapshot && !(compaction?.phase === "observing" && compaction.cancelling),
  );
  const showWorkingDirectory = Boolean(
    snapshot?.canChangeWorkingDirectory === true &&
    snapshot.unsettledExecutionId === null &&
    !submissionPending &&
    !chat.knownExecutionId &&
    !pendingInputRemoval &&
    !compacting,
  );
  const hasComposerImages = composer.draftImages.length > 0 || composerUploads.images.length > 0;
  const imageBlocked = hasComposerImages && selection?.supportsImages === false;
  const tooManyImages = composer.draftImages.length > maxUserImages;
  const [deferredPrompt, showDeferredPrompt] = useState<DeferredPrompt | null>(null);
  const deferredIntent = useRef<DeferredPrompt | null>(null);
  const setDeferredPrompt = useCallback((next: DeferredPrompt | null) => {
    deferredIntent.current = next;
    showDeferredPrompt(next);
  }, []);
  const queueStart = chat.queueStart;
  // A captured prompt can finish waiting even if the user switches to another tab.
  const draftWorkPending = uploadsPending || deferredPrompt !== null;
  useLayoutEffect(() => {
    if (!draftWorkPending) return;
    onDraftWorkPendingChange(sessionId, true);
    return () => onDraftWorkPendingChange(sessionId, false);
  }, [sessionId, draftWorkPending, onDraftWorkPendingChange]);
  const [deferredError, setDeferredError] = useState<string | null>(null);
  const uploading = composerUploads.images.map(({ id }) => id);
  const promptDraft = capturePromptDraft(composer, uploading);
  const waitingToQueue =
    workingDirectoryLocked || executionSettingsSaving || composerUploads.images.length > 0;
  const canQueue = Boolean(
    active &&
    snapshot &&
    canPersist &&
    !deferredPrompt &&
    !state.selectedProviderUnavailable &&
    canEnqueuePrompt(chat, snapshot, selection, promptDraft, true),
  );
  const queueMode = Boolean(
    queueStart ||
    indicatorSnapshot?.unsettledExecutionId ||
    indicatorSnapshot?.admissionFenced ||
    run.status === "accepted" ||
    submissionPending ||
    (chat.pendingPrompt?.status === "sending" && canQueue) ||
    compacting ||
    waitingToQueue ||
    deferredPrompt ||
    run.queueInterruptId ||
    queue.list?.held ||
    queue.list?.entries.length,
  );
  const executionPaused = run.status === "paused";
  const composerSelection =
    labels.selectedProviderUnavailable && labels.run.status !== "paused" ? null : labels.selection;
  const activeWork = watching && (run.status === "running" || run.status === "compacting");
  // A new reading anchor changes the watch, not the confirmed execution.
  const activity = activeWork ? runActivity(confirmed) : null;
  const settlement = indicatorSnapshot?.lastSettlement;
  // Keep the status fallback until the matching row arrives, or if the run has no row.
  const failureInTranscript =
    run.status === "failed" &&
    facts?.window.rows.some(
      ({ entry }) => entry.executionError && entry.entry.executionId === settlement?.executionId,
    );
  const retryAt = activeWork
    ? rateLimitRetryTime(run.status, indicatorSnapshot?.rateLimitRetryAt)
    : null;
  const providerWait =
    activeWork || (watching && executionPaused)
      ? providerWaitRows(providerHealth, sessionId, Date.now(), !executionPaused)
      : [];
  const { start, stopTarget, resumeCheckpoint, pendingResumeOperationId } = run;
  const deferredStop = !start && !stopTarget && !resumeCheckpoint ? deferredPrompt : null;
  const startInterruptKey = start
    ? `${start.kind}/${start.operationId}`
    : deferredStop?.operationId;
  const canStop = start
    ? commands.canInterruptStart(sessionId, start)
    : !!(deferredStop || stopTarget);
  const stopRun = () => {
    if (start) void commands.interruptStart(sessionId, start).then(() => queue.refresh());
    else if (deferredStop && deferredIntent.current === deferredStop) setDeferredPrompt(null);
    else if (stopTarget) void commands.stop(sessionId, stopTarget);
  };
  const canResume = Boolean(
    !start &&
    (state.canContinue || (!closing && run.queueCheckpoint)) &&
    !pendingResumeOperationId &&
    !workingDirectoryLocked &&
    !executionSettingsSaving &&
    !deferredPrompt,
  );
  const resumePaused =
    executionPaused &&
    canResume &&
    (hasComposerImages || composer.draft.trim() || indicatorSnapshot?.stopAction === "interrupt")
      ? (event: MouseEvent) => {
          if (!usesTouchInput(event)) composerInput.current?.focus({ preventScroll: true });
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
        .then(refreshQueue);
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
  const modelPresentation = useMemo(
    () =>
      composerModelPresentation(
        composerSelection,
        models.options,
        !labels.selectedProviderUnavailable,
      ),
    [composerSelection, models.options, labels.selectedProviderUnavailable],
  );
  const error = chat.error || stop?.error || startInterrupt?.error;
  const canEdit = Boolean(snapshot && canChangeHistory && !compacting);
  const editingContext = useMemo(
    () => ({
      controller: messageEditing,
      sessionId,
      draft: chat.messageEdit,
      preview: editPreview,
      checkingReceipt: checkingEdit,
      uploads: editUploads,
      active,
      selection,
      canEdit,
    }),
    [
      messageEditing,
      sessionId,
      chat.messageEdit,
      editPreview,
      checkingEdit,
      editUploads,
      active,
      selection,
      canEdit,
    ],
  );
  function choose(next: LlmSelection) {
    if (!selectionLocked) selectModel(sessionId, next);
  }

  const prompt =
    editPreview && indicatorSnapshot?.historyRevision === editPreview.expectedHistoryRevision
      ? editPreview
      : queue.prompt;
  const renderPrepass = useMemo<RenderPrepass | undefined>(() => {
    if (
      !prompt &&
      !indicatorSnapshot?.pendingResponse &&
      !indicatorSnapshot?.pendingInputs.some((input) => input.isClaimed)
    )
      return undefined;
    return (entries, viewport) => (
      <PendingTranscript
        snapshot={indicatorSnapshot}
        prompt={prompt}
        entries={entries}
        viewport={viewport}
        context={statusContext}
      />
    );
  }, [indicatorSnapshot, statusContext, prompt]);
  const renderEmptyState = () =>
    !prompt && (showWorkingDirectory || workingDirectoryLocked) && snapshot ? (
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
        snapshot={indicatorSnapshot}
        commands={commands}
        removals={removals}
        queue={{ ...queue, prompt }}
        ready={Boolean(observed)}
        focusComposer={() => composerInput.current?.focus({ preventScroll: true })}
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
                  void commands.checkPromptQueueReceipt(sessionId).then(queue.refresh);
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
        state={state}
        showRunStatus={!activity && !failureInTranscript}
        settlementError={settlement?.error}
        providerWait={providerWait}
        providerResponseWarning={Boolean(indicatorSnapshot?.providerResponseWarning)}
        pauses={executionPaused ? (indicatorSnapshot?.pauses ?? []) : []}
        onResumePaused={resumePaused}
        rateLimitRetryTime={retryAt}
        continuationStatus={chat.pendingContinuation?.status ?? null}
        editStatus={chat.messageEdit?.submission ? chat.messageEdit : null}
        operations={operations}
        canPersist={canPersist}
        executionSettingsSaving={executionSettingsSaving}
        onCheckReceipt={() => void commands.checkReceipt(sessionId)}
        onRetrySubmission={() => void commands.retryOriginalSubmission(sessionId)}
        onCheckContinuation={() => void commands.checkContinuationReceipt(sessionId)}
        onRetryContinuation={() => void commands.retryOriginalContinuation(sessionId)}
        onCheckEdit={() => void messageEditing.reconcile(sessionId)}
        onRetryEdit={() => void messageEditing.reconcile(sessionId, "retry")}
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
            liveExecutionId={activity ? confirmed?.snapshot?.unsettledExecutionId : null}
            activity={
              providerWait.length || retryAt !== null
                ? null
                : quietPhase(activity, confirmed?.snapshot)
            }
            seekingLatest={live.seekingLatest}
            drafts={live.ready?.drafts}
            stagedDrafts={incoming?.drafts}
            {...pane}
            beforeNavigate={onTranscriptNavigate}
            responseStatusContext={statusContext}
            emptyState={renderEmptyState()}
            renderPrepass={renderPrepass}
            composerInput={composerInput}
            questions={{
              client,
              sessionId,
              connected: ready,
              notice: questionCursor,
              panelRef: questionPanel,
              focusFrom:
                focusOnOpen && ready && live.position.followsLatest ? composerInput : undefined,
              onQuestionAvailability: setHasQuestion,
            }}
            notice={
              <TranscriptNotice
                error={live.error}
                status={live.projection && live.ready ? "Showing last known transcript." : null}
                onRetry={
                  live.projection?.retryable !== false ? () => sync.retry(sessionId) : undefined
                }
              />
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
              saveError={subagentProviderError}
              onSave={(ids) => commands.saveSubagentProviders(sessionId, ids)}
            />
          )
        }
        indicators={
          <SessionIndicators
            contextUsage={
              sameContextModel(contextSelection, displaySnapshot?.latestLlmSelection ?? null)
                ? (displaySnapshot?.contextUsage ?? null)
                : null
            }
            contextWindow={contextSelection?.contextWindow ?? null}
            compaction={{
              offerCompact,
              reserveCompactWidth: cached?.snapshot?.canCompact === true,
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
                        void commands.compact(sessionId, snapshot, defaultSelection);
                    }
                  : undefined,
            }}
            workingTime={displaySnapshot?.workingTime ?? null}
            agentTimeClient={client}
            active={watching}
            fenced={indicatorSnapshot?.admissionFenced ?? true}
            sessionId={sessionId}
            usageActive={active && visible}
            usageBusy={usageBusy}
            usageRefresh={usageRefresh}
            pushedUsage={display?.metrics ?? null}
            promptCache={promptCache}
          />
        }
        text={composer.draft}
        hasImages={hasComposerImages}
        imagePreviews={
          <DraftImagePreviews
            sessionId={sessionId}
            images={composer.draftImages}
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
        {...modelPresentation}
        modelBinding={composerSelection}
        onModelChange={(key) => {
          const option = models.options.find((model) => model.key === key);
          if (option) choose(selectModelOption(option, selection?.reasoningEffort));
        }}
        onReasoningChange={(effort) => {
          if (selection) choose({ ...selection, reasoningEffort: effort });
        }}
        selectionLocked={selectionLocked}
        configurationPending={executionSettingsSaving}
        canSend={canQueue}
        canContinue={canResume}
        continuationAvailable={state.continuationAvailable}
        run={run}
        queueDraft={queueMode}
        canStop={canStop}
        startInterruptKey={startInterruptKey}
        activityEnabled={active}
        activityClient={ready ? client : null}
        activitySessionId={sessionId}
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
          if (run.releaseQueue) {
            void commands.resumePromptQueue(sessionId, run.releaseQueue).then(() => {
              queue.refresh();
              acceptSnapshot();
            });
            return;
          }
          if (!composerUploads.pending() && snapshot)
            void commands.continueSession(
              sessionId,
              run.target ?? snapshot,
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
      data-awaiting-history={
        (active && !live.ready && !live.error && !live.projection) || undefined
      }
      class={staging ? "chat-view transcript-chat-candidate" : "chat-view"}
      role={tabbed ? "tabpanel" : "region"}
      aria-label={tabbed ? undefined : chat.title}
      aria-labelledby={tabbed ? `tab-${sessionId}` : undefined}
    >
      <BrowserViewer
        sessionId={sessionId}
        active={active}
        visible={visible}
        refresh={refresh}
        browserRefresh={browserRefresh}
        layoutStore={browserLayout}
        onReturnToQuestion={hasQuestion ? () => questionPanel.current?.focus() : undefined}
      >
        {renderChat}
      </BrowserViewer>
    </section>
  );
}
