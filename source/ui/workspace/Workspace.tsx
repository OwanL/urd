import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState } from "preact/hooks";
import { BuildBanner } from "../build-management/BuildBanner.tsx";
import { BuildsClient } from "../build-management/BuildsClient.ts";
import { useBuilds } from "../build-management/useBuilds.ts";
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
import { settleComposerHeight } from "../chat/composer/useComposerSizing.ts";
import { WorkspacePersistence } from "./WorkspacePersistence.ts";
import { emptyWorkspaceCommandState, WorkspaceCommands } from "./WorkspaceCommands.ts";
import type { WorkspaceCommandState } from "./WorkspaceCommands.ts";
import { ChatTabs } from "./tabs/ChatTabs.tsx";
import { savedTabMoveAnchor } from "./tabs/TabOrder.ts";
import { useCompactTabs } from "./tabs/useCompactTabs.ts";
import { WorkspaceChatPane } from "./WorkspaceChatPane.tsx";
import { useWorkspaceViewport } from "./useWorkspaceViewport.ts";
import {
  SubagentNavigationContext,
  type SubagentLink,
} from "../chat/subagents/SubagentNavigation.ts";
import { SubagentView } from "../chat/subagents/SubagentView.tsx";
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
import { conversationId, useTranscriptHandoff, type Conversation } from "./useTranscriptHandoff.ts";
import { TranscriptHandoffStatus } from "./TranscriptHandoffStatus.tsx";
import { useBreadcrumbFocus } from "./useBreadcrumbFocus.ts";
import { followLatest } from "../sessions/transcript/TranscriptPosition.ts";
import { createTranscriptSync } from "../sessions/transcript/TranscriptSync.ts";
import { SnoozeClient } from "./snooze/SnoozeClient.ts";
import { SnoozedChatsButton } from "./snooze/SnoozedChatsButton.tsx";
import { rememberSnoozedChats } from "./snooze/SnoozedWorkspace.ts";
import { useSnoozedChats } from "./snooze/useSnoozedChats.ts";
import type { SetupState } from "../setup/SetupDialog.tsx";
import "./workspace.css";

const buildsClient = new BuildsClient(new URL(window.location.href));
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

export interface WorkspaceProps {
  providerClient: ProviderClient;
  // The first Send waits for setup so it starts with the chosen defaults.
  setup?: SetupState;
  profileConfigurationRevision?: number;
  onProfileConfigurationChanged?: () => void;
}

export function Workspace({
  providerClient: providers,
  setup = "complete",
  profileConfigurationRevision = 0,
  onProfileConfigurationChanged,
}: WorkspaceProps) {
  const [sync] = useState(() => createTranscriptSync(new URL(location.href)));
  const [persistence] = useState(
    () =>
      new WorkspacePersistence(
        () => sessionStorage,
        storageKey,
        (id) => sync.forgetReadingState(id),
      ),
  );
  const workspace = usePersistedWorkspace(persistence);
  const { isClosed } = workspace;
  const setupComplete = setup === "complete";
  const models = useModelOptions(providers, setupComplete);
  const preferences = usePreferences(preferencesClient);
  const refreshPreferences = preferences.refresh;
  const refreshProviderOptions = models.providersChanged;
  useMotionPreference(preferences.ui.alwaysAnimate);
  useEffect(() => {
    if (profileConfigurationRevision === 0) return;
    void refreshPreferences();
    refreshProviderOptions();
  }, [profileConfigurationRevision, refreshPreferences, refreshProviderOptions]);
  const [promotedChat, setPromotedChat] = useState<{
    id: string;
    operationId: string;
    failed?: boolean;
  } | null>(null);
  const newChat = useNewChatDraft(sessions, workspace.access, (id, operationId) =>
    setPromotedChat({ id, operationId }),
  );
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
  useEffect(() => {
    if (previousSetup.current === "required" && setupComplete) void refreshPreferences();
    previousSetup.current = setup;
  }, [setup, setupComplete, refreshPreferences]);
  const loaded = setupComplete && snoozed.ready ? workspace.loaded : null;
  const [recoveryDismissed, dismissRecovery] = useState(false);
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

  const [settingsOpen, setSettingsOpen] = useState(false);
  const [settingsTab, setSettingsTab] = useState<SettingsTab>("providers");
  const builds = useBuilds(buildsClient);
  const refreshBuilds = builds.refresh;
  useEffect(() => {
    if (settingsOpen && settingsTab === "builds") void refreshBuilds();
  }, [settingsOpen, settingsTab, refreshBuilds]);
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
    sync.forget(id);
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
  const events = useSessionEvents(
    workspace.updateTitle,
    navigation.forget,
    isClosed,
    loaded !== null || setup === "required",
    openTabs,
    activeId,
    requestSnoozeRefresh,
    playAttentionSound,
    sync,
    setupComplete ? tabSync : undefined,
    setupComplete ? navigation.membership : undefined,
    metricsCandidates,
    onProfileConfigurationChanged,
  );
  const [inspection, setInspection] = useState<Conversation | null>(null);
  const destination = useMemo(
    () =>
      activeId === null
        ? null
        : inspection?.rootId === activeId
          ? inspection
          : { rootId: activeId, path: rootPath },
    [activeId, inspection],
  );
  const transcriptPaused = events.connectionState === "paused";
  const handoff = useTranscriptHandoff(
    sync,
    destination,
    openTabs,
    transcriptPaused ? null : events.streamId,
    transcriptPaused,
    events.registered,
  );
  const shownActiveId = handoff.visible?.rootId ?? null;
  const promotedId = promotedChat?.id === activeId ? promotedChat.id : null;
  const showingAcceptedDraft = promotedId !== null && shownActiveId !== promotedId;
  useLayoutEffect(() => {
    if (promotedChat && !showingAcceptedDraft) setPromotedChat(null);
  }, [promotedChat, showingAcceptedDraft]);
  const visibleSession = conversationId(handoff.visible);
  const stagingSession = conversationId(handoff.staging);
  const promotedFailed = showingAcceptedDraft && promotedChat?.failed === true;
  useLayoutEffect(() => {
    if (!showingAcceptedDraft || promotedFailed || !stagingSession) return;
    const exposeFailedTab = () => {
      if (sync.read(stagingSession).error)
        setPromotedChat((chat) =>
          chat?.id === promotedId && !chat.failed ? { ...chat, failed: true } : chat,
        );
    };
    const unsubscribe = sync.listen(stagingSession, exposeFailedTab);
    exposeFailedTab();
    return unsubscribe;
  }, [promotedFailed, promotedId, showingAcceptedDraft, stagingSession, sync]);
  // A promoted tab appears at reveal, or on failure so the user can retry it.
  // Keep the exposed tab in the strip during retries, even if its run is busy.
  const shownTabs =
    showingAcceptedDraft && !promotedFailed ? openTabs.filter((id) => id !== promotedId) : openTabs;
  const { visibleTabs, menuTabs, workingTabs, workingTabId } = projectWorkspaceTabs(
    shownTabs,
    shownActiveId,
    pinnedTabs,
    layout !== null && !tabView?.readFailed,
    events,
    promotedFailed ? promotedId : null,
  );
  const { recordVisibleStrip, selectAfterTabDisappears } = navigation;
  useLayoutEffect(() => {
    if (tabsReady && selectedId && isSnoozed(selectedId)) selectAfterTabDisappears(selectedId);
    recordVisibleStrip(
      workingTabId
        ? [workingTabId, ...visibleTabs.filter((id) => id !== workingTabId)]
        : visibleTabs,
    );
  }, [
    isSnoozed,
    recordVisibleStrip,
    selectAfterTabDisappears,
    selectedId,
    tabsReady,
    visibleTabs,
    workingTabId,
  ]);
  const breadcrumbFocus = useBreadcrumbFocus(
    conversationId(destination),
    visibleSession,
    handoff.reveal,
  );
  const inspected = handoff.visible?.path.length ? handoff.visible : null;
  const stagingChild = handoff.staging?.path.length ? handoff.staging : null;
  const stagingPrimary = stagingChild ? null : stagingSession;
  const inspect = (rootId: string, path: readonly SubagentLink[], source?: "breadcrumb") => {
    if (isClosed(rootId) || isClosing(rootId) || isSnoozed(rootId)) return false;
    breadcrumbFocus.navigate(source === "breadcrumb" ? (path.at(-1)?.id ?? rootId) : null);
    navigation.open(rootId);
    // Only start ahead of the effect for known visible tabs; the effect handles
    // navigation that must first reconcile tab membership.
    const next = { rootId, path };
    const watching = openTabs.includes(rootId) && access.read().activeId === rootId;
    if (watching) handoff.begin(next);
    setInspection(path.length ? next : null);
    return watching;
  };
  function navigateDisplayedTranscript() {
    // Explicit navigation belongs to the pane the user can see, not a tab still loading.
    const shown = handoff.visible;
    return shown !== null && inspect(shown.rootId, shown.path);
  }
  useEffect(() => {
    if (inspection && !openTabs.includes(inspection.rootId) && !closing.has(inspection.rootId))
      setInspection(null);
  }, [inspection, openTabs, closing]);
  const [draftWork, setDraftWork] = useState<ReadonlySet<string>>(() => new Set());
  const onDraftWorkPendingChange = useCallback((id: string, pending: boolean) => {
    setDraftWork((previous) => {
      if (previous.has(id) === pending) return previous;
      const next = new Set(previous);
      if (pending) next.add(id);
      else next.delete(id);
      return next;
    });
  }, []);
  const retained = openTabs.filter(
    (id) => (id === shownActiveId && !inspected) || draftWork.has(id),
  );
  const shown =
    stagingPrimary && !retained.includes(stagingPrimary) ? [...retained, stagingPrimary] : retained;
  const canPersist = workspace.access.canPersist();
  const connected = tabsReady && events.connected;
  // Reconcile workspace journals on reconnect, including commands from views no longer mounted.
  useEffect(() => {
    if (!connected) return;
    const stopEditWatch = messageEditing.watchPendingReceipts();
    const stopCommandWatch = commands.watchPendingReceipts();
    return () => {
      stopEditWatch();
      stopCommandWatch();
    };
  }, [commands, connected, messageEditing]);
  const canCheckFirstSend = connected && canPersist && newChat.view.storageIssue === null;
  const localDraft = newChat.draft;
  useEffect(() => {
    if (canCheckFirstSend) void localDraft.check();
  }, [canCheckFirstSend, localDraft]);
  const lastPaneWasNewChat = useRef(false);
  const retainingNewChat = lastPaneWasNewChat.current && !visibleSession && !!stagingSession;
  const showingNewChat =
    setupComplete &&
    (showingAcceptedDraft ||
      retainingNewChat ||
      (activeId === null && (selectedId === null || tabsReady)));
  useLayoutEffect(() => {
    lastPaneWasNewChat.current = showingNewChat;
  }, [showingNewChat]);
  // Baseline the restored tab strip before animating user or workspace changes.
  const tabsMotionReady = useRef(false);
  const animateTabs =
    tabsReady && (tabsMotionReady.current || shownActiveId !== null || showingNewChat);
  useLayoutEffect(() => {
    if (animateTabs) tabsMotionReady.current = true;
  }, [animateTabs]);
  // The old pane is still mounted during the render that reveals the new pane.
  const outgoingInput = promotedId && !showingNewChat ? newChat.input.current : null;
  const outgoingFocus = outgoingInput?.closest(".chat-view")?.contains(document.activeElement);
  const spareHeight = outgoingInput ? parseFloat(getComputedStyle(outgoingInput).marginBottom) : 0;
  const handoffPromotedComposer = useCallback(
    (id: string, node: HTMLTextAreaElement | null) => {
      if (id !== promotedId || !node) return;
      settleComposerHeight(node, spareHeight);
      if (outgoingFocus && document.activeElement === document.body)
        node.focus({ preventScroll: true });
    },
    [promotedId, spareHeight, outgoingFocus],
  );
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
  const providerHealth = useProviderHealth(
    providers,
    connected ? events.streamId : null,
    events.healthRevision,
  );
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
    (events.connected ? events.error : null);

  const viewport = useWorkspaceViewport();
  const compact = useCompactTabs(viewport);
  // Switching layouts replaces the keyed tab bar, including any focused menu.
  const focusedBar = document.activeElement?.closest(".chat-tab-bar");
  useLayoutEffect(() => {
    if (!focusedBar || focusedBar.isConnected || document.activeElement !== document.body) return;
    const selected = viewport.current?.querySelector<HTMLButtonElement>(
      '.chat-tab-bar [role="tab"][aria-selected="true"]',
    );
    (selected ?? newChatButton.current)?.focus({ preventScroll: true });
  });
  const providerWarning = providerWarningVisible(providerHealth) && (
    <ProviderHealthWarning health={providerHealth} focusFallback={settingsAnchor} />
  );
  const view = (
    <main ref={viewport} class="workspace">
      <header class="top-strip">
        <ChatTabs
          key={compact ? "menu" : "strip"}
          compact={compact}
          tabs={(compact ? menuTabs : visibleTabs).map((id) => ({
            id,
            title: chats[id]?.title ?? "Chat",
            pinned: pinnedTabs.has(id),
            status: events.statuses[id],
            knownStatus: events.knownStatuses[id],
            questionStatus: events.questionStatuses[id],
            closeAvailable:
              connected &&
              !events.questionStatuses[id] &&
              commands.canClose(id, events.statuses[id]),
            snoozeAvailable:
              connected &&
              events.statuses[id] === "idle" &&
              !draftWork.has(id) &&
              commands.canClose(id, "idle"),
            closing: commandState.closing.has(id),
          }))}
          closingIds={commandState.closing}
          workingTabs={workingTabs.map((id) => ({ id, title: chats[id]?.title ?? "Chat" }))}
          metricsStore={events.metricsStore}
          activeId={shownActiveId}
          animateChanges={animateTabs}
          opening={
            (!showingAcceptedDraft || promotedFailed) &&
            handoff.staging &&
            stagingSession &&
            handoff.staging.rootId !== shownActiveId
              ? { tabId: handoff.staging.rootId, session: stagingSession, sync }
              : null
          }
          unread={events.unread}
          onOpen={(id) => inspect(id, [])}
          workingTabId={workingTabId}
          onOpenWorkingTab={(id) => inspect(id, [])}
          modelOptions={models.options}
          loadSubagents={loadSubagents}
          onOpenSubagent={inspect}
          onClose={closeTab}
          onSnooze={(id, until) => snoozed.change(id, { until })}
          canArrange={connected && tabView?.canArrange === true}
          onReorder={(sessionId, anchor) => {
            if (!layout) return false;
            const beforeId = savedTabMoveAnchor(layout.tabs, anchor);
            return beforeId !== undefined && tabSync.arrange({ sessionId, beforeId });
          }}
          onTogglePin={(sessionId) =>
            tabSync.arrange({ sessionId, pinned: !pinnedTabs.has(sessionId) })
          }
          emptyFocusTarget={newChatButton}
        />
        {!compact && providerWarning}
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
        {compact && providerWarning}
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
      <BuildBanner builds={builds} onManage={() => openSettings("builds")} />
      <Settings
        open={settingsOpen}
        anchor={settingsAnchor}
        client={providers}
        preferences={preferences}
        builds={builds}
        tab={settingsTab}
        onTabChange={setSettingsTab}
        onClose={() => setSettingsOpen(false)}
        onChanged={models.providersChanged}
        onProviderReady={models.providerReady}
        profileConfigurationRevision={profileConfigurationRevision}
      />
      {error && (
        <div class="workspace-error" role="alert">
          {error}
        </div>
      )}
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
      {!recoveryDismissed && loaded?.recoveredChats && (
        <div class="workspace-error" role="alert">
          <div class="draft-recovery" tabIndex={0}>
            Restored the last saved snapshot for damaged drafts: {loaded.recoveredChats}
          </div>
          <button type="button" onClick={() => dismissRecovery(true)}>
            Dismiss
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
      <SubagentNavigationContext.Provider
        value={(child) => {
          if (child.parentId === shownActiveId) inspect(shownActiveId, [child]);
        }}
      >
        <div class="transcript-chat-stack">
          <div class="workspace-notices">
            <div
              class={`transcript-notice connection-feedback ${disconnected ? "is-disconnected" : ""}`}
              role="status"
              hidden={
                connected ||
                events.connectionState === "paused" ||
                (!setupComplete && !disconnected)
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
            <TranscriptHandoffStatus
              sync={sync}
              staging={stagingSession}
              visible={visibleSession}
            />
          </div>
          {showingNewChat && (
            <WorkspaceNewChat
              local={newChat}
              accepted={showingAcceptedDraft ? promotedChat : null}
              interruptError={
                showingAcceptedDraft &&
                promotedChat &&
                commandState.startInterrupts[promotedChat.id]?.start.kind === "message" &&
                commandState.startInterrupts[promotedChat.id]?.start.operationId ===
                  promotedChat.operationId
                  ? (commandState.startInterrupts[promotedChat.id]?.error ?? null)
                  : null
              }
              interruptFirstSend={(id, operationId) =>
                commands.interruptStart(id, { kind: "message", operationId })
              }
              canInterruptFirstSend={(id, operationId) =>
                commands.canInterruptStart(id, { kind: "message", operationId })
              }
              suspended={retainingNewChat && !showingAcceptedDraft}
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
          {[inspected, stagingChild].map((child) => {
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
                onNavigate={(path, source) => inspect(child.rootId, path, source)}
                sync={sync}
                active={id === visibleSession}
                staging={id === stagingSession}
                onTranscriptReady={breadcrumbFocus.reveal}
                onTranscriptNavigate={navigateDisplayedTranscript}
              />
            );
          })}
          {shown.length ? (
            shown.map((id) => (
              <WorkspaceChatPane
                key={id}
                waitForWindow={
                  (shownActiveId !== null || showingAcceptedDraft) && id === stagingPrimary
                }
                client={sessions}
                providerClient={providers}
                sessionId={id}
                workspace={workspace}
                defaultSelection={defaultSelection}
                active={id === shownActiveId && !inspected}
                sync={sync}
                staging={id === stagingPrimary}
                held={id === shownActiveId && stagingSession !== null}
                transcriptPaused={transcriptPaused}
                onTranscriptReady={breadcrumbFocus.reveal}
                onTranscriptNavigate={navigateDisplayedTranscript}
                onTranscriptSend={(session) => {
                  // Selection is intent. A journaled Send belongs to the composer that dispatched it.
                  if (session !== conversationId(destination)) {
                    sync.setPosition(session, followLatest);
                    inspect(session, []);
                  } else sync.seekTailForSend(session);
                }}
                onComposerMount={handoffPromotedComposer}
                pasteEnabled={!settingsOpen}
                onDraftWorkPendingChange={onDraftWorkPendingChange}
                commands={commands}
                messageEditing={messageEditing}
                stop={commandState.stopping[id]}
                resuming={commandState.resuming?.[id]}
                checking={commandState.checking[id] ?? false}
                checkingContinuation={commandState.checkingContinuations[id] ?? false}
                models={models}
                preferences={preferences}
                connected={connected}
                unavailable={events.knownStatuses[id] === "unavailable"}
                closing={commandState.closing.has(id)}
                providerHealth={id === activeId && !inspected ? providerHealth : noProviderHealth}
                canPersist={canPersist}
                questionsNotice={events.questionNotices[id] ?? null}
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
              />
            ))
          ) : showingNewChat || inspected ? null : (
            <div class="empty-workspace" />
          )}
        </div>
      </SubagentNavigationContext.Provider>
    </main>
  );
  return <PreferencesContext.Provider value={preferences}>{view}</PreferencesContext.Provider>;
}
