import { useContext, useEffect, useState } from "preact/hooks";
import { RequestError } from "../../http/RequestError.ts";
import { TranscriptNotice } from "../../sessions/transcript/TranscriptNotice.tsx";
import type { TranscriptSync } from "../../sessions/transcript/TranscriptSync.ts";
import { TranscriptViewport } from "../transcript/viewport/TranscriptViewport.tsx";
import { useTranscriptPane } from "../transcript/viewport/useTranscriptPane.ts";
import type { SessionClient } from "../../sessions/SessionClient.ts";
import type { SubagentViewSnapshot } from "../../sessions/SessionSnapshot.ts";
import { MessageEditingContext } from "../message-editing/EditableMessage.tsx";
import { SubagentComposer } from "./SubagentComposer.tsx";
import { quietPhase, runActivity } from "../activity/RunActivity.ts";
import { OpeningConversationContext, SubagentNavigationContext } from "./SubagentNavigation.ts";
import type { SubagentLink } from "../../sessions/SubagentCall.ts";
import "./subagent-view.css";

interface SubagentViewProps {
  client: SessionClient;
  path: readonly SubagentLink[];
  rootId: string;
  rootTitle: string;
  onNavigate: (path: readonly SubagentLink[], source?: "breadcrumb") => void;
  sync: TranscriptSync;
  tabbed?: boolean;
  active?: boolean;
  staging?: boolean;
  onTranscriptReady?(session: string): void;
  onTranscriptNavigate?(): boolean;
  connected: boolean;
  questionsNotice: string | null;
}

const pollInterval = 1000;

export function SubagentView({
  client,
  path,
  rootId,
  rootTitle,
  onNavigate,
  sync,
  tabbed = true,
  active = true,
  staging = false,
  onTranscriptReady,
  onTranscriptNavigate,
  connected,
  questionsNotice,
}: SubagentViewProps) {
  const opening = useContext(OpeningConversationContext);
  const child = path[path.length - 1];
  const id = child?.id;
  const {
    view: transcript,
    incoming,
    ...pane
  } = useTranscriptPane(sync, id ?? "", staging, onTranscriptReady);
  const [view, setView] = useState<{
    id: string;
    snapshot: SubagentViewSnapshot;
  } | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [visible, setVisible] = useState(() => !document.hidden);

  useEffect(() => {
    const change = () => setVisible(!document.hidden);
    document.addEventListener("visibilitychange", change);
    return () => document.removeEventListener("visibilitychange", change);
  }, []);

  useEffect(() => {
    if (!id || !connected || !visible) return;
    const controller = new AbortController();
    let timer: ReturnType<typeof setTimeout> | undefined;
    setError(null);
    async function read() {
      try {
        const result = await client.getSubagentView(id!, controller.signal);
        if (controller.signal.aborted) return;
        if (result.parentId !== child?.parentId) throw new Error("Subagent parent has changed.");
        setView({ id: id!, snapshot: result });
        setError(null);
        if (result.live) timer = setTimeout(() => void read(), pollInterval);
      } catch (failure) {
        if (controller.signal.aborted) return;
        if (failure instanceof RequestError && failure.status === 404) {
          setView(null);
          setError("Subagent unavailable.");
          return;
        }
        setError(failure instanceof Error ? failure.message : "Unable to load subagent.");
        timer = setTimeout(() => void read(), pollInterval);
      }
    }
    void read();
    return () => {
      controller.abort();
      clearTimeout(timer);
    };
  }, [client, id, child?.parentId, connected, visible]);

  const current = view?.id === id ? view : null;
  const activity =
    active && connected && transcript.sessionFacts === "confirmed"
      ? runActivity(transcript.ready)
      : null;
  return (
    <section
      id={active ? "chat-view" : undefined}
      class={staging ? "subagent-view transcript-chat-candidate" : "subagent-view"}
      inert={staging}
      role={tabbed ? "tabpanel" : "region"}
      aria-label={tabbed ? undefined : current?.snapshot.title || child?.title || rootTitle}
      aria-labelledby={tabbed ? `tab-${rootId}` : undefined}
    >
      <nav class="subagent-breadcrumb" aria-label="Conversation path">
        <button
          type="button"
          aria-busy={opening === rootId || undefined}
          onClick={() => onNavigate([], "breadcrumb")}
        >
          {rootTitle || rootId}
        </button>
        {path.map((item, index) => (
          <span class="subagent-breadcrumb-item" key={item.id}>
            <span aria-hidden="true">/</span>
            {index === path.length - 1 ? (
              <span aria-current="page">{current?.snapshot.title || item.title || item.id}</span>
            ) : (
              <button
                type="button"
                aria-busy={opening === item.id || undefined}
                onClick={() => onNavigate(path.slice(0, index + 1), "breadcrumb")}
              >
                {item.title || item.id}
              </button>
            )}
          </span>
        ))}
      </nav>
      {!connected && (
        <p class="subagent-view-status" role="status">
          Disconnected.
        </p>
      )}
      {connected && error && (
        <p class="subagent-view-status" role="status">
          {error}
        </p>
      )}
      {id && (
        <SubagentNavigationContext.Provider
          value={(next) => {
            if (next.parentId === id) onNavigate([...path, next]);
          }}
        >
          <MessageEditingContext.Provider value={null}>
            {visible && (
              <TranscriptViewport
                key={transcript.invalidation}
                client={client}
                sessionId={id}
                window={incoming?.window ?? null}
                target={incoming?.target ?? null}
                position={transcript.position}
                active={active}
                liveExecutionId={activity ? transcript.ready?.snapshot?.unsettledExecutionId : null}
                activity={quietPhase(activity, transcript.ready?.snapshot)}
                seekingLatest={transcript.seekingLatest}
                drafts={transcript.ready?.drafts}
                stagedDrafts={incoming?.drafts}
                {...pane}
                beforeNavigate={onTranscriptNavigate}
                questions={{ client, sessionId: rootId, connected, notice: questionsNotice }}
                notice={
                  <TranscriptNotice
                    error={transcript.error}
                    onRetry={
                      transcript.projection?.retryable !== false ? () => sync.retry(id) : undefined
                    }
                  />
                }
              />
            )}
          </MessageEditingContext.Provider>
        </SubagentNavigationContext.Provider>
      )}
      {id && (
        <SubagentComposer
          key={id}
          sessionId={id}
          snapshot={current?.snapshot ?? null}
          active={active && connected && visible && current !== null}
        />
      )}
    </section>
  );
}
