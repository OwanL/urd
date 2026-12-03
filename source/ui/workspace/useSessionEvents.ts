import { useEffect, useMemo, useRef, useState } from "preact/hooks";
import {
  SessionEvents,
  type AttentionKind,
  type SessionChangeDetails,
  type SessionEventCallbacks,
} from "../sessions/SessionEvents.ts";
import { ToolDraftStore } from "../sessions/ToolDrafts.ts";
import { WorkingSessionMetricsStore } from "./WorkingSessionMetricsStore.ts";
import type { WorkspaceCommandAccess } from "./WorkspaceCommands.ts";
import { applySessionTitle } from "./WorkspaceState.ts";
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
  access: WorkspaceCommandAccess,
  forget: (ids: Iterable<string>) => void,
  isClosed: (id: string) => boolean,
  ready: boolean,
  open: readonly string[],
  active: string | null,
  refreshSnoozed: () => void,
  playAttention: (kind: AttentionKind) => void,
  refreshWorkspaceTabs?: () => void,
  membership?: { refresh(): void; pause(): void },
  metricsCandidates: readonly string[] = noMetricsCandidates,
  onTranscript?: SessionEventCallbacks["transcript"],
) {
  const [notices, setNotices] = useState<Record<string, SessionChangeDetails & { notice: string }>>(
    {},
  );
  const [draftStore] = useState(() => new ToolDraftStore());
  const [metricsStore] = useState(() => new WorkingSessionMetricsStore());
  const [browserRefresh, setBrowserRefresh] = useState<Record<string, number>>({});
  const [activity, setActivity] = useState(emptySessionActivity);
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
  const [watched, setWatched] = useState<string | null>(null);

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
      refreshSnoozed();
      refreshWorkspaceTabs?.();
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
      setNotices({});
      metricsStore.clear();
    }
    const events = new SessionEvents(new URL(window.location.href), {
      connected(boot, nextStreamId) {
        draftStore.boot(boot);
        connectedStream = nextStreamId;
        reconnectView();
      },
      registered(stream, open) {
        if (onTranscript && visible) setRegistered({ stream, open: new Set(open) });
      },
      attention: playAttention,
      change(session, notice, details) {
        if (isClosed(session)) return;
        setNotices((previous) => ({ ...previous, [session]: { notice, ...details } }));
      },
      status(session, status, title, hasPendingUserQuestion, questionsNotice) {
        if (!isBusySessionStatus(status) || hasPendingUserQuestion) metricsStore.delete(session);
        if (status === "unavailable") {
          if (desired.current.active === session) draftStore.clear();
          forget([session]);
          return;
        }
        if (isClosed(session)) return;
        draftStore.status(session, status);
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
        const state = access.read();
        const titled = applySessionTitle(state, session, title);
        if (titled !== state) access.save(titled);
      },
      metrics(session, value) {
        if (visible && !isClosed(session)) metricsStore.set(session, value);
      },
      sessionsChanged() {
        if (visible) membership?.refresh();
      },
      browser(session) {
        if (!visible || isClosed(session)) return;
        setBrowserRefresh((previous) => ({
          ...previous,
          [session]: (previous[session] ?? 0) + 1,
        }));
      },
      transcript(name, frame, characters) {
        if (visible && !isClosed(frame.session)) onTranscript?.(name, frame, characters);
      },
      toolDraft(draft) {
        if (isClosed(draft.session) || desired.current.active !== draft.session) return;
        draftStore.apply(draft);
      },
      snoozeChanged() {
        if (visible) refreshSnoozed();
      },
      workspaceTabsChanged() {
        if (visible) refreshWorkspaceTabs?.();
      },
      disconnected() {
        connectedStream = null;
        resetView();
        draftStore.disconnect();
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
      const watched = visible && active && !onTranscript ? [active] : [];
      events.update(visible ? open : [], watched, candidates);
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
          draftStore.clear();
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
      if (onTranscript) {
        connectedStream = null;
        resetView();
      }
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
      draftStore.disconnect();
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
    access,
    forget,
    isClosed,
    membership,
    ready,
    refreshSnoozed,
    draftStore,
    metricsStore,
    playAttention,
    refreshWorkspaceTabs,
    onTranscript,
  ]);

  useEffect(() => {
    if (watched !== active) {
      setNotices({});
      setWatched(active);
    }
    draftStore.watch(active && open.includes(active) ? active : null);
    setActivity((previous) => retainOpenSessionActivity(previous, open, observed, active));
    refreshRegistration.current();
  }, [observed, active, watched, open, draftStore, metricsCandidates]);
  const connected = connectionState === "connected";
  const observedSessions = new Set(observed);
  return {
    draftStore,
    metricsStore,
    connected,
    connectionState,
    streamId,
    registered: registered?.stream === streamId ? registered.open : null,
    change: watched === active && active ? (notices[active] ?? null) : null,
    browserRefresh,
    provisioning,
    unread: activity.unread,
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
