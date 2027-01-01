import { useEffect, useMemo, useRef, useState } from "preact/hooks";
import { SessionEvents, type AttentionKind } from "../../sessions/SessionEvents.ts";
import type { TranscriptSync } from "../../sessions/transcript/TranscriptSync.ts";
import { WorkingSessionMetricsStore } from "./WorkingSessionMetricsStore.ts";
import type { WorkspaceTabSync } from "../tabs/WorkspaceTabSync.ts";
import {
  emptySessionActivity,
  isBusySessionStatus,
  pendingQuestionStatus,
  recordSessionStatus,
  resetSessionTransitionStatuses,
  retainOpenSessionActivity,
} from "./SessionActivity.ts";

const maxObservedSessions = 128;
const noMetricsCandidates: readonly string[] = [];
type SessionConnectionState = "connecting" | "connected" | "disconnected" | "paused";

// Page lifetime owns the stream; mounted conversations only consume handshakes.
export function useSessionEvents(
  updateTitle: (id: string, title: string | null) => void,
  forget: (ids: Iterable<string>) => void,
  isClosed: (id: string) => boolean,
  ready: boolean,
  open: readonly string[],
  active: string | null,
  refreshSnoozed: () => void,
  playAttention: (kind: AttentionKind) => void,
  transcript?: Pick<TranscriptSync, "receive" | "enableRowSplices" | "prepareInitialWatch">,
  tabs?: Pick<WorkspaceTabSync, "refresh" | "returnTab">,
  membership?: { refresh(): void; pause(): void },
  metricsCandidates: readonly string[] = noMetricsCandidates,
  profileConfigurationChanged?: () => void,
) {
  const [metricsStore] = useState(() => new WorkingSessionMetricsStore());
  const [browserRefresh, setBrowserRefresh] = useState<Record<string, number>>({});
  const [activity, setActivity] = useState(emptySessionActivity);
  const [healthRevision, setHealthRevision] = useState<number | null>(null);
  const [provisioning, setProvisioning] = useState<string | null>(null);
  const [connectionState, setConnectionState] = useState<SessionConnectionState>("connecting");
  const [hasConnected, setHasConnected] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [streamId, setStreamId] = useState<string | null>(null);
  const [registered, setRegistered] = useState<{
    stream: string;
    open: ReadonlySet<string>;
  } | null>(null);
  const refreshRegistration = useRef<() => void>(() => {});
  // Match the server's per-page bound without dropping tabs, drafts or the active view.
  const observed = useMemo(
    () =>
      open.length <= maxObservedSessions
        ? open
        : [...new Set([...(active ? [active] : []), ...open])].slice(0, maxObservedSessions),
    [open, active],
  );
  const desired = useRef({ open: observed, active, metricsCandidates });
  desired.current = { open: observed, active, metricsCandidates };

  useEffect(() => {
    if (!ready) return;
    let streamStarted = false;
    let visible = false;
    let connectedStream: string | null = null;
    let viewedBefore = false;
    let membershipPaused = false;
    function reconnectView() {
      if (!visible || connectedStream === null) return;
      setStreamId(connectedStream);
      setConnectionState("connected");
      setHasConnected(true);
      profileConfigurationChanged?.();
      refreshSnoozed();
      tabs?.refresh();
      setError(null);
      // Browser pages may have changed while the view wasn't registered.
      if (viewedBefore)
        setBrowserRefresh((previous) => {
          const next: Record<string, number> = {};
          for (const session of desired.current.open) next[session] = (previous[session] ?? 0) + 1;
          return next;
        });
      viewedBefore = true;
      membership?.refresh();
    }
    function resetView() {
      setStreamId(null);
      setRegistered(null);
      setActivity(resetSessionTransitionStatuses);
      metricsStore.clear();
    }
    const events = new SessionEvents(new URL(window.location.href), {
      connected(_boot, nextStreamId, capabilities) {
        connectedStream = nextStreamId;
        if (capabilities.rowSplices) transcript?.enableRowSplices(nextStreamId);
        setHealthRevision(capabilities.providerHealthHints ? 0 : null);
        reconnectView();
      },
      initialTranscript(stream, open, signal) {
        if (visible) return transcript?.prepareInitialWatch(stream, open, signal);
      },
      registered(stream, open) {
        if (visible) setRegistered({ stream, open: new Set(open) });
      },
      attention: playAttention,
      status(session, status, title, hasPendingUserQuestion, questionsNotice) {
        if (!isBusySessionStatus(status) || hasPendingUserQuestion) metricsStore.delete(session);
        if (status === "unavailable") {
          forget([session]);
          return;
        }
        if (isClosed(session)) return;
        setActivity((previous) =>
          recordSessionStatus(
            previous,
            session,
            status,
            desired.current.active,
            hasPendingUserQuestion,
            questionsNotice,
          ),
        );
        updateTitle(session, title);
      },
      metrics(session, value) {
        if (visible && !isClosed(session)) metricsStore.set(session, value);
      },
      sessionsChanged() {
        if (visible) membership?.refresh();
      },
      browser(session) {
        if (!visible || !desired.current.open.includes(session) || isClosed(session)) return;
        setBrowserRefresh((previous) => ({
          ...previous,
          [session]: (previous[session] ?? 0) + 1,
        }));
      },
      transcript(name, frame, characters) {
        if (visible && !isClosed(frame.session)) transcript?.receive(name, frame, characters);
      },
      providerHealthAttention() {
        if (visible) setHealthRevision((revision) => (revision ?? 0) + 1);
      },
      profileConfigurationChanged() {
        if (visible) profileConfigurationChanged?.();
      },
      snoozeChanged() {
        if (visible) refreshSnoozed();
      },
      workspaceTabsChanged() {
        if (visible) tabs?.refresh();
      },
      workspaceTabReturned(sessionId, revision) {
        if (visible) tabs?.returnTab(sessionId, revision);
      },
      disconnected() {
        connectedStream = null;
        resetView();
        setConnectionState(visible ? "disconnected" : "paused");
        // Reconnection replay restores an in-flight download; stale notices are dropped.
        setProvisioning(null);
      },
      provisioning(stage, detail) {
        setProvisioning(stage === "downloading" && detail ? detail : null);
      },
      error(message) {
        if (!visible) return;
        setError(message);
        if (connectedStream === null) setConnectionState("disconnected");
      },
    });
    function updateRegistration() {
      const { open, active, metricsCandidates } = desired.current;
      const candidates = visible
        ? metricsCandidates.filter((id) => open.includes(id) && id !== active)
        : [];
      metricsStore.retain(new Set(candidates));
      // Keep only the host-wide stream when hidden. No tab or transcript subscriptions.
      events.update(visible ? open : [], [], candidates);
    }
    refreshRegistration.current = updateRegistration;
    function activate() {
      const nextVisible = !document.hidden;
      if (visible !== nextVisible || !streamStarted) {
        visible = nextVisible;
        updateRegistration();
        if (!visible) {
          pauseMembership();
          resetView();
          setConnectionState("paused");
        } else if (connectedStream === null) {
          setConnectionState("connecting");
          if (membershipPaused) membership?.refresh();
        } else reconnectView();
        if (visible) membershipPaused = false;
      }
      if (streamStarted) return;
      streamStarted = true;
      events.start();
    }
    function pauseMembership() {
      membership?.pause();
      membershipPaused = true;
    }
    function recover() {
      const wasVisible = visible;
      activate();
      if (wasVisible && visible) membership?.refresh();
    }
    function suspend() {
      visible = false;
      streamStarted = false;
      pauseMembership();
      events.stop();
      connectedStream = null;
      resetView();
      setConnectionState("paused");
    }
    document.addEventListener("visibilitychange", activate);
    document.addEventListener("freeze", suspend);
    document.addEventListener("resume", activate);
    window.addEventListener("pagehide", suspend);
    window.addEventListener("pageshow", activate);
    window.addEventListener("focus", recover);
    window.addEventListener("online", recover);
    activate();
    return () => {
      streamStarted = false;
      events.stop();
      metricsStore.clear();
      setConnectionState("disconnected");
      setStreamId(null);
      refreshRegistration.current = () => {};
      document.removeEventListener("visibilitychange", activate);
      document.removeEventListener("freeze", suspend);
      document.removeEventListener("resume", activate);
      window.removeEventListener("pagehide", suspend);
      window.removeEventListener("pageshow", activate);
      window.removeEventListener("focus", recover);
      window.removeEventListener("online", recover);
    };
  }, [
    updateTitle,
    forget,
    isClosed,
    membership,
    ready,
    refreshSnoozed,
    metricsStore,
    playAttention,
    profileConfigurationChanged,
    tabs,
    transcript,
  ]);

  const observedSessions = useMemo(() => new Set(observed), [observed]);
  useEffect(() => {
    // Each new registration replays a browser hint, even for chats without pages.
    setBrowserRefresh((previous) =>
      Object.fromEntries(Object.entries(previous).filter(([id]) => observedSessions.has(id))),
    );
  }, [observedSessions]);
  useEffect(() => {
    setActivity((previous) => retainOpenSessionActivity(previous, open, observed, active));
    refreshRegistration.current();
  }, [observed, active, open, metricsCandidates]);
  const connected = connectionState === "connected";
  return {
    metricsStore,
    connected,
    connectionState,
    streamId,
    registered: registered?.stream === streamId ? registered.open : null,
    browserRefresh,
    healthRevision,
    provisioning,
    unread: activity.unread,
    observedSessions,
    questionNotices: activity.questionNotices,
    questionStatuses: Object.fromEntries(
      open.map((session) => [
        session,
        pendingQuestionStatus(activity, session, connected && observedSessions.has(session)),
      ]),
    ),
    knownStatuses: Object.fromEntries(open.map((session) => [session, activity.statuses[session]])),
    statuses: Object.fromEntries(
      open.map((session) => [
        session,
        // Reconnecting the stream alone does not confirm a chat's last observed status.
        !observedSessions.has(session) ||
        (hasConnected && !connected) ||
        (activity.statuses[session] !== undefined &&
          activity.transitionStatuses[session] === undefined)
          ? "updates-paused"
          : activity.transitionStatuses[session],
      ]),
    ),
    error:
      error ??
      (open.length > observed.length
        ? `Live updates cover ${maxObservedSessions} tabs, including the active tab. Close tabs to restore updates for all.`
        : null),
  };
}
