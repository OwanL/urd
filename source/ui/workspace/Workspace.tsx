import { Fragment, type ComponentChildren } from "preact";
import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState } from "preact/hooks";
import { IconButton } from "../controls/IconButton.tsx";
import { Settings } from "../settings/Settings.tsx";
import type { ProviderClient } from "../providers/ProviderClient.ts";
import { noProviderHealth, providerWarningVisible } from "../providers/ProviderHealth.ts";
import { ProviderHealthWarning } from "../providers/ProviderHealthWarning.tsx";
import { useProviderHealth } from "../providers/useProviderHealth.ts";
import { PreferencesClient } from "../preferences/PreferencesClient.ts";
import { useMotionPreference } from "../preferences/MotionPreference.ts";
import { PreferencesContext, usePreferences } from "../preferences/usePreferences.ts";
import type { SettingsTab } from "../settings/Settings.tsx";
import { SessionClient } from "../sessions/SessionClient.ts";
import { MessageEditing } from "../chat/message-editing/MessageEditing.ts";
import { WorkspacePersistence } from "./WorkspacePersistence.ts";
import { emptyWorkspaceCommandState, WorkspaceCommands } from "./WorkspaceCommands.ts";
import type { WorkspaceCommandState } from "./WorkspaceCommands.ts";
import { ChatTabs } from "./tabs/ChatTabs.tsx";
import { WorkspaceChatPane } from "./WorkspaceChatPane.tsx";
import {
  SubagentNavigationContext,
  type SubagentLink,
} from "../chat/subagents/SubagentNavigation.ts";
import { SubagentView } from "../chat/subagents/SubagentView.tsx";
import type { ReadingPosition } from "../chat/transcript/Transcript.tsx";
import type { TranscriptDisplay } from "../chat/transcript/TranscriptDisplay.ts";
import type { TranscriptNavigationState } from "../chat/transcript/navigation/TranscriptNavigationStorage.ts";
import { forgetTranscriptNavigation } from "../chat/transcript/navigation/useTranscriptNavigation.ts";
import { usePersistedWorkspace } from "./usePersistedWorkspace.ts";
import { useModelOptions } from "../providers/models/useModelOptions.ts";
import { defaultModelSelection } from "./DefaultModelSelection.ts";
import { useWorkspaceNavigation } from "./useWorkspaceNavigation.ts";
import { useNewChatDraft } from "./useNewChatDraft.ts";
import { WorkspaceNewChat } from "./WorkspaceNewChat.tsx";
import { orderedWorkspaceTabs } from "./WorkspaceTabs.ts";
import { projectWorkspaceTabs } from "./WorkspaceTabProjection.ts";
import { WorkspaceTabsClient } from "./WorkspaceTabsClient.ts";
import { WorkspaceTabSync, type WorkspaceTabView } from "./WorkspaceTabSync.ts";
import { useSessionEvents } from "./useSessionEvents.ts";
import { useAttentionSounds } from "./useAttentionSounds.ts";
import { useWorkspaceRetention } from "./useWorkspaceRetention.ts";
import { conversationId, useTranscriptHandoff, type Conversation } from "./useTranscriptHandoff.ts";
import { TranscriptHandoffStatus } from "./TranscriptHandoffStatus.tsx";
import { followLatest } from "../sessions/transcript/TranscriptPosition.ts";
import type { TranscriptViewportMode } from "./TranscriptViewportMode.ts";
import type { SessionEventCallbacks } from "../sessions/SessionEvents.ts";
import { SnoozeClient } from "./snooze/SnoozeClient.ts";
import { SnoozedChatsButton } from "./snooze/SnoozedChatsButton.tsx";
import { rememberSnoozedChats } from "./snooze/SnoozedWorkspace.ts";
import { useSnoozedChats } from "./snooze/useSnoozedChats.ts";
import type { SetupState } from "../setup/SetupDialog.tsx";
import "./workspace.css";

const sessions = new SessionClient(new URL(window.location.href));
const snoozeClient = new SnoozeClient(new URL(window.location.href));
const tabsClient = new WorkspaceTabsClient(new URL(window.location.href));
const loadSubagents = (rootId: string, signal: AbortSignal) =>
  sessions.getLiveSubagents(rootId, signal);
const preferencesClient = new PreferencesClient(new URL(window.location.href));
const storageKey = "urd.workspace.v1";
const noTabs: readonly string[] = [];
const rootPath: readonly SubagentLink[] = [];
const storageRetryLabels = { read: "Retry read", write: "Retry save", cleanup: "Retry cleanup" };

function TranscriptChatStack({ children }: { children: ComponentChildren }) {
  return <div class="projected-chat-stack">{children}</div>;
}

export interface WorkspaceProps {
  providerClient: ProviderClient;
  transcript?: TranscriptDisplay;
  transcriptViewport?: TranscriptViewportMode | undefined;
  transcriptError?: string | null;
  // The first Send waits for setup so it starts with the chosen defaults.
  setup?: SetupState;
}

export function Workspace({
  providerClient: providers,
  transcript,
  transcriptViewport,
  transcriptError,
  setup = "complete",
}: WorkspaceProps) {
  const [persistence] = useState(
    () => new WorkspacePersistence(() => sessionStorage, storageKey, forgetTranscriptNavigation),
  );
  const workspace = usePersistedWorkspace(persistence);
  const { isClosed } = workspace;
  const setupComplete = setup === "complete";
  const models = useModelOptions(providers, setupComplete);
  const preferences = usePreferences(preferencesClient);
  useMotionPreference(preferences.ui.alwaysAnimate);
  const newChat = useNewChatDraft(sessions, workspace.access);
  const [commandState, setCommandState] = useState<WorkspaceCommandState>(
    emptyWorkspaceCommandState,
  );
  const [refresh, setRefresh] = useState(0);
  const refreshSnapshot = useCallback(() => setRefresh((value) => value + 1), []);
  const [commands] = useState(
    () =>
      new WorkspaceCommands(
        sessions,
        workspace.access,
        setCommandState,
        refreshSnapshot,
        preferences.saveBlocks,
      ),
  );
  const [messageEditing] = useState(
    () => new MessageEditing(sessions, workspace.access, refreshSnapshot),
  );
  const snoozed = useSnoozedChats(snoozeClient, setupComplete);
  const { chats: snoozedChats, isSnoozed, refresh: refreshSnoozed } = snoozed;
  const requestSnoozeRefresh = useCallback(() => void refreshSnoozed(), [refreshSnoozed]);
  const previousSetup = useRef(setup);
  const { refresh: refreshPreferences } = preferences;
  useEffect(() => {
    if (previousSetup.current === "required" && setupComplete) void refreshPreferences();
    previousSetup.current = setup;
  }, [setup, setupComplete, refreshPreferences]);
  const loaded = setupComplete && snoozed.ready ? workspace.loaded : null;
  const [tabView, setTabView] = useState<WorkspaceTabView | null>(null);
  const [tabSync] = useState(() => new WorkspaceTabSync(tabsClient, setTabView));
  useEffect(() => () => tabSync.close(), [tabSync]);
  useEffect(() => {
    if (loaded) tabSync.refresh();
  }, [loaded, tabSync]);
  const isClosing = useCallback((id: string) => commands.status.closing.has(id), [commands]);
  const navigation = useWorkspaceNavigation(
    sessions,
    { ...workspace, loaded },
    isSnoozed,
    newChat.draft.hidesSession,
    isClosing,
  );
  const access = workspace.access;
  useEffect(() => {
    if (!navigation.ready) return;
    const state = access.read();
    const next = rememberSnoozedChats(state, snoozed.chats, isClosed);
    if (next !== state) access.save(next);
  }, [access, isClosed, navigation.ready, snoozed.chats, workspace.state]);

  // Receipt reconciliation and reading positions belong to the workspace, not a mounted chat.
  useEffect(() => {
    if (!navigation.ready) return;
    const stopEditWatch = messageEditing.watchPendingReceipts();
    const stopCommandWatch = commands.watchPendingReceipts();
    return () => {
      stopEditWatch();
      stopCommandWatch();
    };
  }, [commands, messageEditing, navigation.ready]);
  const readingPositions = useRef(new Map<string, ReadingPosition>());
  const transcriptPositions = useRef(new Map<string, TranscriptNavigationState>());
  const [settingsOpen, setSettingsOpen] = useState(false);
  const [settingsTab, setSettingsTab] = useState<SettingsTab>("providers");
  const openSettings = (tab?: SettingsTab) => {
    if (tab) setSettingsTab(tab);
    void preferences.refresh();
    setSettingsOpen(true);
  };
  const settingsAnchor = useRef<HTMLButtonElement>(null);
  const newChatButton = useRef<HTMLButtonElement>(null);
  const { lastSelection, chats } = workspace.state;
  const layout = tabView?.layout ?? null;
  const orderedTabs = useMemo(
    () => orderedWorkspaceTabs(workspace.state.tabs, layout),
    [workspace.state.tabs, layout],
  );
  const pinnedTabs = useMemo(() => new Set(layout?.tabs.slice(0, layout.pinnedCount)), [layout]);
  const tabsReady = navigation.ready && tabView !== null;
  // Keep the saved chat intact until closure is confirmed; only hide it from the live view.
  const { closing, unconfirmedCloses } = commandState;
  const openTabs = useMemo(() => {
    if (!tabsReady) return noTabs;
    const hidden = new Set(snoozedChats.map((chat) => chat.sessionId));
    return orderedTabs.filter((id) => !closing.has(id) && !hidden.has(id));
  }, [tabsReady, closing, snoozedChats, orderedTabs]);
  const selectedId = workspace.state.activeId;
  const activeId = selectedId && openTabs.includes(selectedId) ? selectedId : null;
  const forgetClosed = (id: string) => {
    transcriptViewport?.sync.forget(id);
    navigation.forget([id]);
  };
  const discoveringModels = models.loading || models.refreshing;
  const defaultSelection = useMemo(
    () =>
      navigation.ready
        ? defaultModelSelection(
            models.options,
            lastSelection,
            navigation.lastUsedSelection,
            discoveringModels,
          )
        : null,
    [
      discoveringModels,
      lastSelection,
      models.options,
      navigation.lastUsedSelection,
      navigation.ready,
    ],
  );
  const playAttentionSound = useAttentionSounds(preferences.ui.attentionSounds);
  const metricsCandidates = useMemo(
    () =>
      layout !== null && !tabView?.readFailed
        ? openTabs.filter((id) => id !== activeId && !pinnedTabs.has(id))
        : noTabs,
    [layout, tabView?.readFailed, openTabs, activeId, pinnedTabs],
  );
  const onTranscript = useMemo<SessionEventCallbacks["transcript"]>(
    () => transcriptViewport?.sync.receive.bind(transcriptViewport.sync),
    [transcriptViewport],
  );
  const events = useSessionEvents(
    workspace.access,
    navigation.forget,
    isClosed,
    loaded !== null,
    openTabs,
    activeId,
    requestSnoozeRefresh,
    playAttentionSound,
    tabSync.refresh,
    navigation.membership,
    metricsCandidates,
    onTranscript,
  );
  const [inspection, setInspection] = useState<Conversation | null>(null);
  const destination = useMemo(
    () =>
      activeId === null
        ? null
        : transcriptViewport && inspection?.rootId === activeId
          ? inspection
          : { rootId: activeId, path: rootPath },
    [activeId, inspection, transcriptViewport],
  );
  const transcriptPaused = events.connectionState === "paused";
  const handoff = useTranscriptHandoff(
    transcriptViewport?.sync,
    destination,
    openTabs,
    transcriptPaused ? null : events.streamId,
    transcriptPaused,
    events.registered,
  );
  const shownActiveId = handoff.visible?.rootId ?? null;
  const visibleSession = conversationId(handoff.visible);
  const stagingSession = conversationId(handoff.staging);
  const ChatStack = transcriptViewport ? TranscriptChatStack : Fragment;
  const { visibleTabs, workingTabs } = projectWorkspaceTabs(
    openTabs,
    shownActiveId,
    pinnedTabs,
    layout !== null && !tabView?.readFailed,
    events,
  );
  const { recordVisibleStrip, selectAfterTabDisappears } = navigation;
  useLayoutEffect(() => {
    if (tabsReady && selectedId && isSnoozed(selectedId)) selectAfterTabDisappears(selectedId);
    recordVisibleStrip(visibleTabs);
  }, [isSnoozed, recordVisibleStrip, selectAfterTabDisappears, selectedId, tabsReady, visibleTabs]);
  const inspected = transcriptViewport
    ? handoff.visible?.path.length
      ? handoff.visible
      : null
    : inspection?.rootId === shownActiveId
      ? inspection
      : null;
  const stagingChild = handoff.staging?.path.length ? handoff.staging : null;
  const stagingPrimary = stagingChild ? null : stagingSession;
  const inspect = (rootId: string, path: readonly SubagentLink[]) => {
    if (isClosed(rootId) || isClosing(rootId) || isSnoozed(rootId)) return;
    navigation.open(rootId);
    // Only start ahead of the effect for known visible tabs; the effect handles
    // navigation that must first reconcile tab membership.
    const next = { rootId, path };
    if (openTabs.includes(rootId) && access.read().activeId === rootId) handoff.begin(next);
    setInspection(path.length ? next : null);
  };
  useEffect(() => {
    if (inspection && !openTabs.includes(inspection.rootId) && !closing.has(inspection.rootId))
      setInspection(null);
  }, [inspection, openTabs, closing]);
  const [uploading, setUploading] = useState<ReadonlySet<string>>(() => new Set());
  const onUploadsPendingChange = useCallback((id: string, pending: boolean) => {
    setUploading((previous) => {
      if (previous.has(id) === pending) return previous;
      const next = new Set(previous);
      if (pending) next.add(id);
      else next.delete(id);
      return next;
    });
  }, []);
  const retained = useWorkspaceRetention(
    transcriptViewport && inspected ? null : shownActiveId,
    openTabs,
    transcriptViewport ? null : (transcript?.retainedTabs ?? null),
    uploading,
  );
  const shown =
    stagingPrimary && !retained.includes(stagingPrimary) ? [...retained, stagingPrimary] : retained;
  useEffect(() => {
    for (const id of readingPositions.current.keys())
      if (isClosed(id)) readingPositions.current.delete(id);
    for (const id of transcriptPositions.current.keys())
      if (isClosed(id)) transcriptPositions.current.delete(id);
  }, [openTabs, isClosed]);
  const canPersist = workspace.access.canPersist();
  const connected = tabsReady && events.connected;
  const canCheckFirstSend = connected && canPersist && newChat.view.storageIssue === null;
  const localDraft = newChat.draft;
  useEffect(() => {
    if (canCheckFirstSend) void localDraft.check();
  }, [canCheckFirstSend, localDraft]);
  const showingNewChat =
    setupComplete && activeId === null && (workspace.state.activeId === null || tabsReady);
  const newChatFocusRequested = useRef(false);
  useLayoutEffect(() => {
    if (!showingNewChat || !newChatFocusRequested.current) return;
    newChatFocusRequested.current = false;
    if (
      document.activeElement === newChatButton.current ||
      document.activeElement === document.body
    )
      newChat.input.current?.focus({ preventScroll: true });
  }, [showingNewChat, newChat.input]);
  const providerHealth = useProviderHealth(providers, connected);
  const disconnected = events.connectionState === "disconnected";
  const connectionLabel = disconnected
    ? "Disconnected from"
    : events.connected
      ? "Loading chats from"
      : "Connecting to";
  const closeError = commandState.closeError;
  function closeTab(id: string) {
    const request = commands.close(id, connected ? events.statuses[id] : undefined, forgetClosed);
    if (isClosing(id)) selectAfterTabDisappears(id);
    return request;
  }
  const error =
    (closeError && chats[closeError.sessionId] ? closeError.message : null) ||
    navigation.error ||
    (events.connected ? events.error : null) ||
    transcriptError;

  const view = (
    <main class="workspace">
      <header class="top-strip">
        <ChatTabs
          tabs={visibleTabs.map((id) => ({
            id,
            title: chats[id]?.title ?? "Chat",
            pinned: pinnedTabs.has(id),
            status: events.statuses[id],
            knownStatus: events.knownStatuses[id],
            questionStatus: events.questionStatuses[id],
            closeAvailable: connected && commands.canClose(id, events.statuses[id]),
            snoozeAvailable:
              connected &&
              events.statuses[id] === "idle" &&
              !uploading.has(id) &&
              commands.canClose(id, "idle"),
            closing: commandState.closing.has(id),
          }))}
          workingTabs={workingTabs.map((id) => ({
            id,
            title: chats[id]?.title ?? "Chat",
            status: events.statuses[id],
          }))}
          metricsStore={events.metricsStore}
          activeId={shownActiveId}
          unread={events.unread}
          onOpen={(id) => inspect(id, [])}
          modelOptions={models.options}
          loadSubagents={loadSubagents}
          onOpenSubagent={inspect}
          onClose={closeTab}
          onSnooze={(id, until) => snoozed.change(id, { until })}
          canArrange={connected && tabView?.canArrange === true}
          onReorder={(sessionId, beforeId) => tabSync.arrange({ sessionId, beforeId })}
          onTogglePin={(sessionId) =>
            tabSync.arrange({ sessionId, pinned: !pinnedTabs.has(sessionId) })
          }
          emptyFocusTarget={newChatButton}
        />
        {providerWarningVisible(providerHealth) && (
          <ProviderHealthWarning health={providerHealth} focusFallback={settingsAnchor} />
        )}
        <IconButton
          buttonRef={newChatButton}
          icon="plus"
          class="new-chat"
          label="New chat"
          placement="below"
          disabled={!setupComplete}
          onClick={() => {
            navigation.openNewChat();
            setInspection(null);
            if (showingNewChat) newChat.input.current?.focus({ preventScroll: true });
            else if (access.read().activeId === null) newChatFocusRequested.current = true;
          }}
        />
        <IconButton
          buttonRef={settingsAnchor}
          icon="settings"
          label="Settings"
          placement="below"
          aria-haspopup="dialog"
          aria-expanded={settingsOpen}
          onClick={() => {
            if (settingsOpen) setSettingsOpen(false);
            else openSettings();
          }}
        />
        <SnoozedChatsButton
          enabled={setupComplete}
          connected={connected}
          ready={snoozed.ready}
          chats={snoozed.chats}
          title={(chat) => chat.title ?? chats[chat.sessionId]?.title ?? "Chat"}
          error={snoozed.error}
          restore={(chat) => snoozed.change(chat.sessionId, { expectedUntil: chat.until })}
          retry={requestSnoozeRefresh}
        />
      </header>
      <Settings
        open={settingsOpen}
        anchor={settingsAnchor}
        client={providers}
        preferences={preferences}
        tab={settingsTab}
        onTabChange={setSettingsTab}
        onClose={() => setSettingsOpen(false)}
        onChanged={models.providersChanged}
        onProviderReady={models.providerReady}
      />
      <div
        class={`connection-feedback ${disconnected ? "is-disconnected" : ""}`}
        role="status"
        hidden={
          connected || events.connectionState === "paused" || (!setupComplete && !disconnected)
        }
      >
        <span>
          {connectionLabel} {window.location.origin}.
          {disconnected && navigation.ready ? " Reconnecting…" : ""}
        </span>
        {!navigation.ready && navigation.error && (
          <button type="button" onClick={navigation.membership.refresh}>
            Retry loading chats
          </button>
        )}
        {!snoozed.ready && snoozed.error && (
          <button type="button" onClick={() => void snoozed.refresh()}>
            Retry loading snoozed chats
          </button>
        )}
      </div>
      {error && (
        <div class="workspace-error" role="alert">
          {error}
        </div>
      )}
      <TranscriptHandoffStatus
        sync={transcriptViewport?.sync}
        staging={stagingSession}
        visible={visibleSession}
      />
      {tabView?.error && (
        <div class="workspace-error" role="alert">
          {tabView.error}{" "}
          {tabView.readFailed && (
            <button type="button" onClick={tabSync.refresh}>
              Retry tab layout
            </button>
          )}
        </div>
      )}
      {[...unconfirmedCloses].some((id) => chats[id]) && (
        <div class="workspace-error" role="alert">
          Chat closure could not be confirmed.{" "}
          <button type="button" onClick={() => void commands.retryCloseChecks(forgetClosed)}>
            Check again
          </button>
        </div>
      )}
      {workspace.storageIssue && (
        <div class="workspace-error" role="alert">
          {workspace.storageIssue.message}{" "}
          <button type="button" onClick={workspace.retryStorage}>
            {storageRetryLabels[workspace.storageIssue.kind]}
          </button>
        </div>
      )}
      {newChat.view.storageIssue && (
        <div class="workspace-error" role="alert">
          {newChat.view.storageIssue}{" "}
          <button type="button" onClick={() => newChat.draft.retryStorage()}>
            Retry New chat storage
          </button>
        </div>
      )}
      {showingNewChat && (
        <WorkspaceNewChat
          local={newChat}
          access={access}
          defaultSelection={defaultSelection}
          models={models}
          preferences={preferences}
          connected={connected}
          pasteEnabled={!settingsOpen}
          refresh={refresh}
          onSetUpProvider={() => openSettings("providers")}
        />
      )}
      {!transcriptViewport && inspected && (
        <SubagentView
          key={inspected.path.at(-1)!.id}
          rootId={inspected.rootId}
          rootTitle={chats[inspected.rootId]?.title || "Chat"}
          path={inspected.path}
          client={sessions}
          display={transcript}
          streamId={events.streamId}
          connected={connected}
          questionsNotice={events.change?.questionsNotice ?? null}
          onNavigate={(path) => inspect(inspected.rootId, path)}
        />
      )}
      <SubagentNavigationContext.Provider
        value={(child) => {
          if (child.parentId === shownActiveId) inspect(shownActiveId, [child]);
        }}
      >
        <ChatStack>
          {transcriptViewport &&
            [inspected, stagingChild].map((child) => {
              if (!child) return null;
              const id = conversationId(child)!;
              return (
                <SubagentView
                  key={id}
                  client={sessions}
                  path={child.path}
                  rootId={child.rootId}
                  rootTitle={chats[child.rootId]?.title || "Chat"}
                  connected={connected}
                  questionsNotice={events.questionNotices[child.rootId] ?? "none"}
                  onNavigate={(path) => inspect(child.rootId, path)}
                  transcriptViewport={transcriptViewport}
                  active={id === visibleSession}
                  staging={id === stagingSession}
                  onTranscriptReady={handoff.reveal}
                />
              );
            })}
          {shown.length ? (
            shown.map((id) => (
              <WorkspaceChatPane
                key={id}
                waitForWindow={shownActiveId !== null && id === stagingPrimary}
                client={sessions}
                providerClient={providers}
                sessionId={id}
                chat={chats[id]!}
                defaultSelection={defaultSelection}
                active={id === shownActiveId && !inspected}
                transcriptViewport={transcriptViewport}
                staging={id === stagingPrimary}
                held={id === shownActiveId && stagingSession !== null}
                transcriptPaused={transcriptPaused}
                onTranscriptReady={handoff.reveal}
                onTranscriptSend={(session) => {
                  // Selection is intent. A journaled Send belongs to the composer that dispatched it.
                  if (!transcriptViewport) return;
                  if (session !== conversationId(destination)) {
                    transcriptViewport.sync.setPosition(session, followLatest);
                    inspect(session, []);
                  } else transcriptViewport.sync.seek(session, { kind: "tail" });
                }}
                onComposerMount={newChat.focusPromotedComposer}
                pasteEnabled={!settingsOpen}
                onUploadsPendingChange={onUploadsPendingChange}
                transcript={transcript}
                streamId={events.streamId}
                commands={commands}
                messageEditing={messageEditing}
                stop={commandState.stopping[id]}
                checking={commandState.checking[id] ?? false}
                checkingContinuation={commandState.checkingContinuations[id] ?? false}
                models={models}
                preferences={preferences}
                connected={connected}
                unavailable={events.knownStatuses[id] === "unavailable"}
                closing={commandState.closing.has(id)}
                providerHealth={id === activeId && !inspected ? providerHealth : noProviderHealth}
                canPersist={canPersist}
                notice={
                  id === activeId
                    ? ((transcript ? events.change?.structureNotice : events.change?.notice) ??
                      null)
                    : null
                }
                snapshotNotice={
                  id === activeId
                    ? ((transcript ? events.change?.snapshotNotice : events.change?.notice) ?? null)
                    : null
                }
                transcriptRemoval={
                  id === activeId ? (events.change?.transcriptRemoval ?? null) : null
                }
                questionsNotice={id === activeId ? (events.change?.questionsNotice ?? null) : null}
                tailExtent={id === activeId ? (events.change?.tailExtent ?? null) : null}
                draftStore={id === activeId && !inspected ? events.draftStore : undefined}
                provisioning={id === activeId ? events.provisioning : null}
                refresh={refresh}
                browserRefresh={events.browserRefresh[id] ?? 0}
                onRefresh={refreshSnapshot}
                onSetUpProvider={() => openSettings("providers")}
                onChooseModels={() => openSettings("model-buckets")}
                editDraft={workspace.editDraft}
                appendDraftImage={workspace.appendDraftImage}
                removeDraftImage={workspace.removeDraftImage}
                selectModel={workspace.selectModel}
                position={readingPositions.current.get(id)}
                onPositionChange={(position) => {
                  if (!isClosed(id)) readingPositions.current.set(id, position);
                }}
                transcriptPosition={transcriptPositions.current.get(id)}
                onTranscriptPositionChange={(position) => {
                  if (!isClosed(id)) transcriptPositions.current.set(id, position);
                }}
              />
            ))
          ) : showingNewChat || inspected ? null : (
            <div class="empty-workspace" />
          )}
        </ChatStack>
      </SubagentNavigationContext.Provider>
    </main>
  );
  return <PreferencesContext.Provider value={preferences}>{view}</PreferencesContext.Provider>;
}
