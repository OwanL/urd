import { useEffect, useState } from "preact/hooks";
import type { ComponentChildren } from "preact";
import type {
  TranscriptEntryDescriptor,
  TranscriptEntryRef,
  TranscriptToolFacts,
  ToolCallLabel,
} from "../../../../sessions/transcript/Messages.ts";
import type { SessionClient } from "../../../../sessions/SessionClient.ts";
import { Icon } from "../../../../controls/Icon.tsx";
import { ToolRow } from "../ToolRow.tsx";
import { isToolCallFailed } from "../ToolRowPresentation.ts";
import { agentAskTexts, agentAnswerText, type AgentCallTexts } from "./AgentCallText.ts";
import "./agent-exchange.css";

// Agent questions and ask/answer calls render as exchanges; their completion rows stay ordinary.
export function isAgentExchange(
  descriptor: TranscriptEntryDescriptor,
  label: ToolCallLabel | null,
): boolean {
  if (!descriptor.tool)
    return descriptor.entry.kind === "user" && Boolean(descriptor.agentQuestion);
  return (
    descriptor.entry.kind === "tool" &&
    (label?.icon === "askAgent" || label?.icon === "answerAgent")
  );
}

// A user entry that carries another agent's question renders as a header over the
// ruled message body instead of a user bubble. It is never editable.
export function AgentQuestionExchange({
  senderTitle,
  body,
}: {
  senderTitle: string | null;
  body: ComponentChildren;
}) {
  return (
    <div class="agent-exchange">
      <div class="tool-row agent-exchange-header">
        <span class="tool-row-icon is-static" role="img" aria-label="Agent question">
          <Icon name="ask" />
        </span>
        <span class="tool-row-title">{senderTitle ?? "An agent"}</span>
        <span class="tool-row-detail">asked</span>
      </div>
      <div class="agent-exchange-body">{body}</div>
    </div>
  );
}

interface LoadedExchange {
  readonly client: SessionClient;
  readonly key: string;
  readonly texts: AgentCallTexts;
  readonly settled: boolean;
}

const maxCachedExchanges = 16;
const recentExchanges = new WeakMap<SessionClient, Map<string, LoadedExchange>>();

function exchangeCache(client: SessionClient) {
  let cache = recentExchanges.get(client);
  if (!cache) {
    cache = new Map();
    recentExchanges.set(client, cache);
  }
  return cache;
}

function useAgentCallExchange(
  client: SessionClient,
  sessionId: string,
  entry: TranscriptEntryRef,
  tool: TranscriptToolFacts,
  isAnswer: boolean,
): LoadedExchange | undefined {
  const { requestId, callId } = tool;
  const { executionId, entryId, historyRevision } = entry;
  const key = JSON.stringify([sessionId, executionId, entryId, historyRevision, requestId, callId]);
  const cache = exchangeCache(client);
  // A replacement surface must measure with the text already shown by the old one,
  // not briefly anchor the viewport against a much shorter excerpt.
  const [loaded, setLoaded] = useState(() => cache.get(key));
  const settled = tool.isClosed && tool.outcome !== null;
  useEffect(() => {
    const retained = cache.get(key);
    // Re-read a formerly open call for its settled result, but keep its text meanwhile.
    if (retained && (retained.settled || !settled)) {
      setLoaded(retained);
      return;
    }
    const controller = new AbortController();
    void client
      .readToolCallTranscript(
        sessionId,
        requestId,
        callId,
        { expectedHistoryRevision: historyRevision, returned: false, full: false },
        controller.signal,
      )
      .then((transcript) => {
        if (!transcript || controller.signal.aborted) return;
        const latest = cache.get(key);
        if (!settled && latest?.settled) {
          setLoaded(latest);
          return;
        }
        const texts = isAnswer
          ? { prompt: null, answer: agentAnswerText(transcript) }
          : agentAskTexts(transcript);
        const exchange = { client, key, texts, settled };
        cache.delete(key);
        cache.set(key, exchange);
        if (cache.size > maxCachedExchanges) cache.delete(cache.keys().next().value!);
        setLoaded(exchange);
      })
      .catch(() => {
        // Keep the last known exchange if rereading the result fails.
      });
    return () => controller.abort();
  }, [cache, client, sessionId, key, historyRevision, requestId, callId, isAnswer, settled]);
  return loaded?.client === client && loaded.key === key ? loaded : cache.get(key);
}

// ask_agent and answer_agent calls render through the exchange layout: their
// ordinary ToolRow header followed by the ruled question and answer text.
export function AgentToolExchange({
  client,
  sessionId,
  entry,
  tool,
  label,
  root,
  paused,
}: {
  client: SessionClient;
  sessionId: string;
  entry: TranscriptEntryRef;
  tool: TranscriptToolFacts;
  label: ToolCallLabel;
  root: HTMLElement | null;
  paused: boolean;
}) {
  // The body shows the full text, so the header drops the label's excerpt.
  const headerLabel = {
    ...label,
    title: label.icon === "answerAgent" ? "Answer" : `Asked ${label.title}`,
    detail: null,
  };
  return (
    <div class={`agent-exchange${label.icon === "answerAgent" ? " is-answer" : ""}`}>
      <ToolRow tool={tool} label={headerLabel} root={root} paused={paused} />
      <AgentToolExchangeBody
        client={client}
        sessionId={sessionId}
        entry={entry}
        tool={tool}
        label={label}
      />
    </div>
  );
}

function AgentToolExchangeBody({
  client,
  sessionId,
  entry,
  tool,
  label,
}: {
  client: SessionClient;
  sessionId: string;
  entry: TranscriptEntryRef;
  tool: TranscriptToolFacts;
  label: ToolCallLabel;
}) {
  const isAnswer = label.icon === "answerAgent";
  const exchange = useAgentCallExchange(client, sessionId, entry, tool, isAnswer);
  const texts = exchange?.texts;
  if (isAnswer) {
    const answer = texts?.answer ?? label.detail;
    return (
      <div class="agent-exchange-body">
        {answer !== null && <p class="agent-exchange-text">{answer}</p>}
      </div>
    );
  }
  const prompt = texts?.prompt ?? label.detail;
  const result =
    tool.isClosed && tool.outcome !== null && exchange?.settled ? exchange.texts : null;
  // Background asks show only the question; their completion rows stay ordinary.
  if (tool.background) {
    return (
      <div class="agent-exchange-body">
        {prompt !== null && <p class="agent-exchange-text agent-exchange-question">{prompt}</p>}
      </div>
    );
  }
  return (
    <div class="agent-exchange-body">
      {prompt !== null && <p class="agent-exchange-text agent-exchange-question">{prompt}</p>}
      {result && tool.outcome === "completed" && (
        <>
          <div class="agent-exchange-label">
            <Icon name="return" />
            Answer
          </div>
          <p class="agent-exchange-text">{result.answer ?? ""}</p>
        </>
      )}
      {result && tool.outcome !== "completed" && (
        <>
          <div class="agent-exchange-label">Not answered</div>
          {isToolCallFailed(tool) && result.answer !== null && (
            <p class="agent-exchange-text agent-exchange-error">{result.answer}</p>
          )}
        </>
      )}
    </div>
  );
}
