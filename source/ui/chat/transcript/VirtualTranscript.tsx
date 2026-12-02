import type { ComponentChildren } from "preact";
import { useEffect, useLayoutEffect, useMemo, useState } from "preact/hooks";
import type { SessionClient } from "../../sessions/SessionClient.ts";
import type { TranscriptTailExtent } from "../../sessions/transcript/Messages.ts";
import type { ToolDraftStore } from "../../sessions/ToolDrafts.ts";
import { IconButton } from "../../controls/IconButton.tsx";
import type { ResponseStatusContext } from "../prepass/PrepassRows.tsx";
import type { TranscriptNavigationState } from "./navigation/TranscriptNavigationStorage.ts";
import type { TranscriptDisplay } from "./TranscriptDisplay.ts";
import type { RenderPrepass } from "./Transcript.tsx";
import { ToolRowInteractionsProvider } from "./tool-calls/ToolRowInteractions.tsx";
import { WorkDisclosure } from "./WorkDisclosure.tsx";
import { VirtualEntry } from "./VirtualEntry.tsx";
import { TranscriptDrafts, useToolTailMotion } from "./TranscriptDrafts.tsx";
import { useTranscriptViewport } from "./viewport/useTranscriptViewport.ts";
import "./transcript.css";

interface VirtualTranscriptProps {
  children?: ComponentChildren;
  renderPrepass?: RenderPrepass | undefined;
  draftStore?: ToolDraftStore | undefined;
  client: SessionClient;
  display: TranscriptDisplay;
  streamId: string | null;
  sessionId: string;
  historyRevision: number | null;
  waitingForSnapshot?: boolean;
  notice: string | null;
  transcriptRemoval: { readonly boot: string; readonly version: number } | null;
  tailExtent?: TranscriptTailExtent | null;
  visible: boolean;
  modelNames?: ReadonlyMap<string, string> | undefined;
  onChooseModels?: (() => void) | undefined;
  navigation: TranscriptNavigationState | undefined;
  onNavigationChange: (state: TranscriptNavigationState) => void;
}

export function VirtualTranscript({
  children,
  renderPrepass,
  draftStore,
  client,
  display,
  streamId,
  sessionId,
  historyRevision,
  waitingForSnapshot = false,
  notice,
  transcriptRemoval,
  tailExtent = null,
  visible,
  modelNames,
  onChooseModels,
  navigation,
  onNavigationChange,
}: VirtualTranscriptProps) {
  const statusContext: ResponseStatusContext = useMemo(
    () => ({ client, sessionId, modelNames: modelNames ?? new Map(), visible, onChooseModels }),
    [client, sessionId, modelNames, visible, onChooseModels],
  );
  const {
    root,
    openWork,
    requestedWork,
    pinned,
    toggleWork,
    scrollRef,
    rememberScroll,
    rows,
    paused,
    measurementEpoch,
    onMeasure,
    onSourceCapture,
    onSourceRestore,
    onPublished,
    tailTop,
    messagesRef,
    followsLatest,
    windowRevision,
    liveWindowStart,
    hasWindow,
    liveWindowEntries,
    windowEntries,
    settledExecutions,
    loading,
    error,
    retry,
    showJumpLatest,
    jumpLatest,
  } = useTranscriptViewport({
    client,
    sessionId,
    historyRevision,
    notice,
    transcriptRemoval,
    tailExtent,
    visible,
    navigation,
    onNavigationChange,
  });

  // A retained first row may stay mounted far above the sticky control. Keep
  // one accessible trigger, carrying its focus across the handoff, not the scroll.
  const focusedTrigger = root?.contains(document.activeElement)
    ? (document.activeElement as HTMLElement | null)?.dataset.workTrigger
    : undefined;
  const pinnedId = pinned?.work.executionId;
  useLayoutEffect(() => {
    if (focusedTrigger)
      root
        ?.querySelector<HTMLButtonElement>(`[data-work-trigger="${CSS.escape(focusedTrigger)}"]`)
        ?.focus({ preventScroll: true });
  }, [root, pinnedId, focusedTrigger]);

  const { motion, enterDraft, enterDurable } = useToolTailMotion(
    sessionId,
    windowRevision,
    liveWindowEntries,
    followsLatest && !paused,
  );
  const entryProps = {
    client,
    display,
    streamId,
    sessionId,
    root,
    paused,
    statusContext,
    onMeasure,
    onSourceCapture,
    onSourceRestore,
    onPublished,
    motion,
  };

  const loadingConversation =
    !hasWindow && !error && (waitingForSnapshot || (visible && historyRevision !== null));
  const [loadingSession, setLoadingSession] = useState<string | null>(null);
  useEffect(() => {
    if (!loadingConversation) {
      setLoadingSession(null);
      return;
    }
    const timer = setTimeout(() => setLoadingSession(sessionId), 200);
    return () => clearTimeout(timer);
  }, [loadingConversation, sessionId]);

  return (
    <div class="transcript-area">
      {error && (
        <p class="transcript-read-error inline-error">
          {error} <button onClick={retry}>Retry</button>
        </p>
      )}
      {loadingConversation && loadingSession === sessionId && (
        <div class="transcript-loading" role="status" aria-label="Loading conversation">
          <div class="transcript-loading-wheel" />
        </div>
      )}
      <div
        class="transcript transcript-virtual"
        ref={scrollRef}
        onScroll={rememberScroll}
        role="region"
        aria-label="Conversation"
        aria-busy={loadingConversation || loading}
        tabIndex={0}
      >
        <div
          class="messages messages-virtual"
          ref={messagesRef}
          style={{ paddingTop: `${tailTop}px` }}
        >
          <ToolRowInteractionsProvider
            client={client}
            sessionId={sessionId}
            historyRevision={historyRevision}
            root={root}
          >
            <TranscriptDrafts
              store={draftStore}
              sessionId={sessionId}
              entries={windowEntries}
              settledExecutions={settledExecutions}
              liveRevision={liveWindowEntries ? windowRevision : null}
              enterDraft={enterDraft}
              durableRows={rows.map(({ key, ...row }) => (
                <VirtualEntry
                  key={key}
                  {...entryProps}
                  {...row}
                  workOpen={row.work !== undefined && openWork.includes(row.work.executionId)}
                  workPinned={row.work?.first && pinnedId === row.work.executionId}
                  workPending={
                    row.work?.first &&
                    openWork.includes(row.work.executionId) !==
                      requestedWork.includes(row.work.executionId)
                  }
                  onToggleWork={toggleWork}
                  measurementEpoch={measurementEpoch}
                  enter={Boolean(row.descriptor.tool) && enterDurable(row.rank - liveWindowStart)}
                />
              ))}
              renderDraft={(draftRow, enter) => (
                <VirtualEntry
                  key={draftRow.key}
                  {...entryProps}
                  saved={undefined}
                  draftRow={draftRow}
                  enter={enter}
                />
              )}
            />
          </ToolRowInteractionsProvider>
          {pinned && (
            <div class="transcript-pinned-work" style={{ height: `${pinned.end}px` }}>
              <div>
                <WorkDisclosure
                  work={pinned.work}
                  open
                  pending={!requestedWork.includes(pinned.work.executionId)}
                  onToggle={toggleWork}
                />
              </div>
            </div>
          )}
          <div class="transcript-tail">
            {renderPrepass?.(rows.map(({ descriptor }) => descriptor))}
            {children}
          </div>
        </div>
      </div>
      {showJumpLatest && (
        <IconButton
          icon="arrow-down"
          label="Jump to latest"
          class="jump-latest"
          onClick={jumpLatest}
        />
      )}
    </div>
  );
}
