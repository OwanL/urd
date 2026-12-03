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
import type { ToolDraftStore } from "../sessions/ToolDrafts.ts";
import type { SessionSnapshot } from "../sessions/SessionSnapshot.ts";
import { preferenceSaveBlocks } from "../preferences/usePreferences.ts";
import type { PreferencesState } from "../preferences/usePreferences.ts";
import type { ProviderClient } from "../providers/ProviderClient.ts";
import type { ProviderHealth } from "../providers/ProviderHealth.ts";
import { providerWaitRows } from "./ProviderWaitPresentation.ts";
import { PendingInputQueue } from "./PendingInputQueue.tsx";
import { deriveChatStatus, rateLimitRetryTime } from "./ChatStatus.ts";
import { ChatStatusDisplay } from "./ChatStatusDisplay.tsx";
import { EmptyChatOverview } from "./EmptyChatOverview.tsx";
import { Transcript } from "./transcript/Transcript.tsx";
import { PendingResponseStatus } from "./prepass/PrepassRows.tsx";
import type { ResponseStatusContext } from "./prepass/PrepassRows.tsx";
import { unanchoredPrepass, uniqueModelNames } from "./prepass/PrepassPresentation.ts";
import type { ReadingPosition } from "./transcript/Transcript.tsx";
import type { TranscriptDisplay } from "./transcript/TranscriptDisplay.ts";
import type { TranscriptNavigationState } from "./transcript/navigation/TranscriptNavigationStorage.ts";
import { compactionBlocksSend, compactionStatus } from "./ChatCommands.ts";
import type { ChatCommands, ChatStopState } from "./ChatCommands.ts";
import type { ChatState } from "./ChatState.ts";
import { useSessionSnapshot } from "../sessions/useSessionSnapshot.ts";
import type { ModelOptionsState } from "../providers/models/useModelOptions.ts";
import { selectModelOption } from "../providers/models/ModelOptions.ts";
import {
  preferredReasoningEffort,
  reasoningEffortOptions,
} from "../providers/models/ReasoningEfforts.ts";
import type {
  TranscriptEntryDescriptor,
  TranscriptEntryRef,
  TranscriptTailExtent,
  UserImage,
} from "../sessions/transcript/Messages.ts";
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
import { useProjectedTranscript } from "../sessions/transcript/useProjectedTranscript.ts";
import type {
  ProjectedTranscriptPosition,
  ProjectedTranscriptTarget,
  ProjectedTranscriptWindow,
} from "../sessions/transcript/ProjectedTranscriptProtocol.ts";
import type { ProjectedTranscriptMode } from "../workspace/ProjectedTranscriptMode.ts";
import "./chat.css";

interface ChatProps {
  client: SessionClient;
  providerClient: ProviderClient;
  sessionId: string;
  active?: boolean;
  onComposerMount?(id: string, input: HTMLTextAreaElement | null): void;
  pasteEnabled: boolean;
  onUploadsPendingChange(id: string, pending: boolean): void;
  transcript?: TranscriptDisplay | undefined;
  projected?: ProjectedTranscriptMode | undefined;
  staging?: boolean;
  held?: boolean;
  transcriptPaused?: boolean;
  onTranscriptReady?(sessionId: string): void;
  onProjectedSend?(sessionId: string): void;
  streamId?: string | null;
  chat: ChatState;
  defaultSelection: LlmSelection | null;
  commands: ChatCommands;
  messageEditing: MessageEditing;
  stop: ChatStopState | undefined;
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
  notice: string | null;
  snapshotNotice?: string | null;
  transcriptRemoval: { readonly boot: string; readonly version: number } | null;
  questionsNotice: string | null;
  tailExtent: TranscriptTailExtent | null;
  draftStore?: ToolDraftStore | undefined;
  provisioning: string | null;
  onRefresh(): void;
  onSetUpProvider(): void;
  onChooseModels(): void;
  editDraft(id: string, text: string): boolean;
  appendDraftImage(id: string, image: UserImage): boolean;
  removeDraftImage(id: string, imageId: string): boolean;
  selectModel(id: string, selection: LlmSelection): boolean;
  position: ReadingPosition | undefined;
  onPositionChange(position: ReadingPosition): void;
  transcriptPosition: TranscriptNavigationState | undefined;
  onTranscriptPositionChange(position: TranscriptNavigationState): void;
}

// Normal startup retains three recent chats plus focused or selected views.
export function Chat({
  client,
  providerClient,
  sessionId,
  active = true,
  onComposerMount,
  pasteEnabled,
  onUploadsPendingChange,
  transcript,
  projected,
  staging = false,
  held = false,
  transcriptPaused = false,
  onTranscriptReady,
  onProjectedSend,
  streamId = null,
  chat,
  defaultSelection,
  commands,
  messageEditing,
  stop,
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
  notice: legacyNotice,
  snapshotNotice = legacyNotice,
  transcriptRemoval,
  questionsNotice,
  tailExtent,
  draftStore,
  provisioning,
  onRefresh,
  onSetUpProvider,
  onChooseModels,
  editDraft,
  appendDraftImage,
  removeDraftImage,
  selectModel,
  position,
  onPositionChange,
  transcriptPosition,
  onTranscriptPositionChange,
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
  const live = useProjectedTranscript(projected?.sync, sessionId);
  const incoming = live?.staging ?? live?.ready ?? null;
  const notice = projected ? (live?.ready?.snapshotNotice ?? null) : legacyNotice;
  const legacy = useSessionSnapshot(
    client,
    sessionId,
    refresh,
    chat.knownExecutionId,
    chat.pending?.status === "sending",
    observeSnapshot,
    snapshotNotice,
    active && ready && !projected,
    transcript === undefined,
  );
  const { history } = legacy;
  const readError = projected ? null : legacy.error;
  const visible = projected ? !transcriptPaused : legacy.visible;
  const questionCursor = live?.ready?.questionsNotice ?? questionsNotice;
  const refreshSession = () => {
    onRefresh();
    projected?.sync.refresh(sessionId);
  };
  const acceptSnapshot = projected
    ? () => projected.sync.refresh(sessionId)
    : legacy.acceptSnapshot;
  const observed = live?.current ? live.ready : null;
  const appliedSnapshot = observed?.snapshot;
  const appliedSnapshotOrder = observed?.snapshotOrder;
  // The displayed chat keeps its applied controls during a held switch. A newly
  // staged retained board must not supply control facts before its watch applies.
  const displayedSnapshot = useRef<SessionSnapshot | null>(null);
  if (!active || !connected || transcriptPaused) displayedSnapshot.current = null;
  else if (appliedSnapshot) displayedSnapshot.current = appliedSnapshot;
  const snapshot = projected
    ? projected.simple
      ? (appliedSnapshot ?? (held ? displayedSnapshot.current : null))
      : (live?.ready?.snapshot ?? (staging ? incoming?.snapshot : null) ?? null)
    : legacy.snapshot;
  useLayoutEffect(() => {
    if (appliedSnapshot) observeSnapshot(appliedSnapshot, null, appliedSnapshotOrder);
  }, [appliedSnapshot, appliedSnapshotOrder, observeSnapshot]);
  const measured = useRef(new WeakSet<ProjectedTranscriptWindow>());
  const currentWindow = live?.current ? live.ready?.window : null;
  useLayoutEffect(() => {
    if (
      staging &&
      currentWindow &&
      measured.current.has(currentWindow) &&
      (!projected?.simple || projected.sync.canApply?.(sessionId, currentWindow))
    )
      onTranscriptReady?.(sessionId);
  }, [staging, currentWindow, projected, onTranscriptReady, sessionId]);
  const projectedApplied = useCallback(
    (window: ProjectedTranscriptWindow) => {
      if (!projected) return;
      measured.current.add(window);
      projected.sync.apply(sessionId, window);
      const after = projected.sync.read(sessionId);
      // A measured retained window can release the handoff without confirming its watch.
      if (
        staging &&
        after.ready?.window === window &&
        (projected.simple ? projected.sync.canApply?.(sessionId, window) : after.current)
      )
        onTranscriptReady?.(sessionId);
    },
    [projected, sessionId, staging, onTranscriptReady],
  );
  const validateProjectedViewport = useCallback(
    (window: ProjectedTranscriptWindow) => projected?.sync.canApply?.(sessionId, window) ?? true,
    [projected, sessionId],
  );
  const projectedIncomplete = useCallback(
    (window: ProjectedTranscriptWindow) => projected?.sync.failLayout?.(sessionId, window),
    [projected, sessionId],
  );
  const seekProjected = useCallback(
    (target: ProjectedTranscriptTarget) => {
      projected?.sync.seek(sessionId, target);
    },
    [projected, sessionId],
  );
  const toggleProjectedFold = useCallback(
    (entry: TranscriptEntryRef, viewportOffset: number) => {
      projected?.sync.toggleFold(sessionId, entry, viewportOffset);
    },
    [projected, sessionId],
  );
  const saveProjectedPosition = useCallback(
    (next: ProjectedTranscriptPosition) => {
      projected?.sync.setPosition(sessionId, next);
    },
    [projected, sessionId],
  );
  const [localSubmission, setLocalSubmission] = useState<string | null>(null);
  const [paintedSubmission, setPaintedSubmission] = useState<string | null>(null);
  const ackMaySettle = !projected?.simple || localSubmission === paintedSubmission;
  // A loopback receipt/placement can arrive before the first paint. Keep feedback beside
  // this composer for at least that paint, even if the transcript already knows the input.
  useLayoutEffect(() => {
    if (!projected?.simple || localSubmission === null) return;
    let painted = 0;
    const nextPaint = requestAnimationFrame(() => {
      painted = requestAnimationFrame(() => setPaintedSubmission(localSubmission));
    });
    return () => {
      cancelAnimationFrame(nextPaint);
      cancelAnimationFrame(painted);
    };
  }, [localSubmission, projected?.simple]);
  const appliedBoard = projected?.simple ? observed : live?.ready;
  const placed =
    localSubmission !== null &&
    (appliedBoard?.placedInputIds.includes(localSubmission) ||
      appliedBoard?.window?.rows.some(
        ({ entry }) => entry.entry.kind === "user" && entry.entry.entryId === localSubmission,
      ));
  useLayoutEffect(() => {
    if ((placed && ackMaySettle) || (chat.error && !chat.pending)) setLocalSubmission(null);
  }, [placed, ackMaySettle, chat.error, chat.pending]);
  const inputSnapshot = projected?.simple ? appliedSnapshot : snapshot;
  const acknowledged =
    localSubmission !== null &&
    !chat.error &&
    (!ackMaySettle ||
      (!placed &&
        !inputSnapshot?.pendingInputs.some((input) => input.submissionId === localSubmission)));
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
  useLayoutEffect(() => {
    if (!uploadsPending) return;
    onUploadsPendingChange(sessionId, true);
    return () => onUploadsPendingChange(sessionId, false);
  }, [sessionId, uploadsPending, onUploadsPendingChange]);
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
  const currentCompactionStatus = compactionStatus(snapshot, compaction);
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
      onChooseModels: chooseModels,
    }),
    [client, sessionId, models.options, visible, notice, chooseModels],
  );
  const pendingResponse = snapshot?.pendingResponse ?? null;
  const state = deriveChatStatus(
    chat,
    snapshot,
    stop,
    ready,
    canPersist,
    pendingInputRemoval || compactionBlocksSend(snapshot, compaction),
    defaultSelection,
    models.availableProviderIds,
  );
  const usageBusy = state.active || chat.pending?.status === "sending";
  const usageRefresh = `${refresh}:${usageBusy ? "" : (notice ?? "")}`;
  const promptCache = usePromptCache(
    sessionId,
    active && visible && snapshot?.sessionId === sessionId,
    `${usageRefresh}:${snapshot?.historyRevision ?? ""}`,
  );
  const canCompact = Boolean(
    active &&
    visible &&
    ready &&
    notice !== null &&
    !readError &&
    snapshot?.canCompact === true &&
    (!compaction || compaction.phase === "settled") &&
    canPersist &&
    state.selection &&
    !chat.pending &&
    !chat.pendingContinuation &&
    !chat.messageEdit &&
    !pendingInputRemoval &&
    !snapshot.admissionFenced &&
    !snapshot.stopRequested &&
    !stop &&
    !workingDirectoryLocked &&
    !executionSettingsSaving,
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
  const selection = state.selection;
  const hasComposerImages = chat.draftImages.length > 0 || composerUploads.images.length > 0;
  const imageBlocked = hasComposerImages && selection?.supportsImages === false;
  const tooManyImages = chat.draftImages.length > maxUserImages;
  const sendingBlocked = imageBlocked || tooManyImages || composerUploads.images.length > 0;
  const paused = state.executionStatus === "paused";
  const composerSelection = state.selectedProviderUnavailable && !paused ? null : selection;
  const watching = active && visible && ready && notice !== null;
  const retrying =
    watching && (state.executionStatus === "running" || state.executionStatus === "compacting");
  const providerWait =
    retrying || (watching && paused) ? providerWaitRows(providerHealth, sessionId, Date.now()) : [];
  const canStop = ready && Boolean(snapshot) && state.active && !snapshot?.requiresRecovery;
  const stopRun = () => {
    if (snapshot && canStop) void commands.stop(sessionId, snapshot, state.stopId);
  };
  const stopPaused =
    paused && canStop && !chat.pending && !chat.pendingContinuation
      ? () => {
          composerInput.current?.focus({ preventScroll: true });
          stopRun();
        }
      : undefined;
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
  const error = readError || chat.error || stop?.error;
  const canEdit = Boolean(
    ready &&
    canPersist &&
    snapshot &&
    !snapshot.admissionFenced &&
    !chat.pending &&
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
    if (!state.selectionLocked) selectModel(sessionId, next);
  }

  const renderPrepass = () =>
    snapshot?.pendingInputs.some((input) => input.isClaimed) || pendingResponse
      ? (entries: readonly TranscriptEntryDescriptor[]) => (
          <>
            <PendingInputQueue
              placement="preparing"
              client={client}
              sessionId={sessionId}
              snapshot={snapshot}
              commands={commands}
              ready={ready}
            />
            {snapshot && pendingResponse && (
              <PendingResponseStatus
                header={pendingResponse.header}
                preparation={unanchoredPrepass(
                  pendingResponse.preparation,
                  entries,
                  snapshot.historyRevision,
                )}
                context={statusContext}
                historyRevision={snapshot.historyRevision}
              />
            )}
          </>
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
        onRefresh={projected ? refreshSession : onRefresh}
        active={active}
        visible={visible}
        refresh={refresh}
      />
    ) : null;
  const renderPendingStatus = () => (
    <>
      <PendingInputQueue
        placement="queued"
        client={client}
        sessionId={sessionId}
        snapshot={snapshot}
        commands={commands}
        ready={ready}
      />
      <ChatStatusDisplay
        error={error}
        workingDirectoryNotice={workingDirectoryNotice}
        showWorkingDirectory={showWorkingDirectory}
        workingDirectoryLocked={workingDirectoryLocked}
        readError={readError}
        onRefresh={projected ? refreshSession : onRefresh}
        provisioning={provisioning}
        state={state}
        settlementError={snapshot?.lastSettlement?.error}
        providerWait={providerWait}
        pauses={paused ? (snapshot?.pauses ?? []) : []}
        canResume={state.canContinue && !workingDirectoryLocked && !executionSettingsSaving}
        onStopPaused={stopPaused}
        rateLimitRetryTime={
          retrying ? rateLimitRetryTime(state.executionStatus, snapshot?.rateLimitRetryAt) : null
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
        {projected && live ? (
          (active || staging) &&
          !transcriptPaused && (
            <projected.Transcript
              key={live.invalidation}
              client={client}
              sessionId={sessionId}
              window={incoming?.window ?? null}
              target={incoming?.target ?? { kind: "tail" }}
              position={live.position}
              active={active}
              seekingLatest={live.seekingLatest}
              drafts={live.ready?.drafts}
              stagedDrafts={projected.simple ? incoming?.drafts : undefined}
              onSeek={seekProjected}
              onToggleFold={toggleProjectedFold}
              onPositionChange={saveProjectedPosition}
              onApplied={projectedApplied}
              appliedWindow={projected.simple ? currentWindow : undefined}
              validateViewport={projected.simple ? validateProjectedViewport : undefined}
              onIncomplete={projected.simple ? projectedIncomplete : undefined}
              responseStatusContext={statusContext}
              emptyState={renderEmptyState()}
              renderPrepass={renderPrepass()}
              notice={
                active && (
                  <>
                    {live.error && (
                      <div class="chat-status" role="alert">
                        {live.error}{" "}
                        {(!live.projection || live.projection.retryable) && (
                          <button type="button" onClick={() => projected.sync.retry(sessionId)}>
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
            </projected.Transcript>
          )
        ) : (
          <Transcript
            client={client}
            display={transcript}
            streamId={streamId}
            history={history}
            historyRevision={snapshot?.historyRevision ?? null}
            waitingForSnapshot={visible && !snapshot && !readError}
            notice={notice}
            transcriptRemoval={transcriptRemoval}
            tailExtent={tailExtent}
            draftStore={draftStore}
            sessionId={sessionId}
            visible={visible && notice !== null}
            position={position}
            onPositionChange={onPositionChange}
            transcriptPosition={transcriptPosition}
            onTranscriptPositionChange={onTranscriptPositionChange}
            onChooseModels={chooseModels}
            renderPrepass={renderPrepass()}
            emptyState={renderEmptyState()}
          >
            {renderPendingStatus()}
          </Transcript>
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
              sameContextModel(selection, snapshot?.latestLlmSelection ?? null)
                ? (snapshot?.contextUsage ?? null)
                : null
            }
            contextWindow={selection?.contextWindow ?? null}
            compaction={{
              canCompact,
              status: currentCompactionStatus,
              message: compaction && "message" in compaction ? compaction.message : null,
              unavailableReason: snapshot?.compactionUnavailableReason ?? null,
              onCheck:
                compaction?.phase === "uncertain" && ready
                  ? projected
                    ? refreshSession
                    : onRefresh
                  : undefined,
              onCancel:
                ready && snapshot && !(compaction?.phase === "observing" && compaction.cancelling)
                  ? () => void commands.cancelCompaction(sessionId, snapshot)
                  : undefined,
              onCompact: () => {
                if (!workingDirectoryGate.current && snapshot)
                  void commands.compact(sessionId, snapshot, canCompact, defaultSelection);
              },
            }}
            workingTime={snapshot?.workingTime ?? null}
            agentTimeClient={client}
            active={active && visible && notice !== null}
            fenced={snapshot?.admissionFenced ?? true}
            sessionId={sessionId}
            usageActive={active && visible}
            usageBusy={usageBusy}
            usageRefresh={usageRefresh}
            pushedUsage={projected ? (appliedBoard?.metrics ?? null) : undefined}
            promptCache={promptCache}
          />
        }
        text={chat.draft}
        submissionNotice={
          projected
            ? acknowledged && chat.pending?.status !== "uncertain"
              ? chat.pending
                ? "Sending…"
                : "Input accepted"
              : null
            : undefined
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
        selectionLocked={state.selectionLocked}
        configurationPending={executionSettingsSaving}
        canSend={
          state.canSend && !sendingBlocked && !workingDirectoryLocked && !executionSettingsSaving
        }
        canContinue={
          state.canContinue &&
          !hasComposerImages &&
          !workingDirectoryLocked &&
          !executionSettingsSaving
        }
        continuationAvailable={state.continuationAvailable}
        working={Boolean(snapshot?.unsettledExecutionId) && !paused}
        stopping={state.executionStatus === "stopping"}
        canStop={canStop}
        executionId={paused ? null : (snapshot?.unsettledExecutionId ?? chat.knownExecutionId)}
        activityEnabled={active}
        activityClient={ready ? client : null}
        activitySessionId={sessionId}
        starting={
          (!snapshot?.unsettledExecutionId || paused) &&
          (state.executionStatus === "accepted" ||
            chat.pending?.status === "sending" ||
            chat.pendingContinuation?.status === "sending")
        }
        backgroundWork={
          state.active &&
          snapshot?.isWaitingForBackgroundTools === true &&
          !snapshot.isCompacting &&
          !snapshot.requiresRecovery
        }
        backgroundTools={ready ? (snapshot?.backgroundTools ?? null) : null}
        onSend={() => {
          if (
            !workingDirectoryGate.current &&
            !sendingBlocked &&
            !composerUploads.pending() &&
            snapshot
          )
            void commands.send(
              sessionId,
              snapshot,
              state.active,
              state.canSend,
              defaultSelection,
              projected
                ? (submissionId) => {
                    setLocalSubmission(submissionId);
                    if (!projected.simple) projected.sync.seek(sessionId, { kind: "tail" });
                    onProjectedSend?.(sessionId);
                  }
                : undefined,
            );
        }}
        onContinue={() => {
          if (!workingDirectoryGate.current && !composerUploads.pending() && snapshot)
            void commands.continueSession(sessionId, snapshot, state.canContinue, defaultSelection);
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
      class={staging ? "chat-view projected-chat-candidate" : "chat-view"}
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
