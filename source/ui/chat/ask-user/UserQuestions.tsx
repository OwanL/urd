import { useEffect, useLayoutEffect, useRef, useState } from "preact/hooks";
import type { RefObject } from "preact";
import { RequestError } from "../../http/RequestError.ts";
import type { SessionClient } from "../../sessions/SessionClient.ts";
import type { UserQuestion } from "../../sessions/inputs/UserQuestion.ts";
import { QuestionPrompt } from "./QuestionPrompt.tsx";
import "./user-questions.css";

// Keep drafts across chat and subagent navigation without persisting answers to browser storage.
const drafts = new Map<string, string>();
const maxDrafts = 32;

function updateDraft(key: string, draft: string) {
  drafts.delete(key);
  if (draft) drafts.set(key, draft);
  if (drafts.size > maxDrafts) drafts.delete(drafts.keys().next().value!);
}

function discardSettledDrafts(sessionId: string, questions: readonly UserQuestion[]) {
  const prefix = `${sessionId}:`;
  for (const key of drafts.keys())
    if (key.startsWith(prefix) && !questions.some(({ id }) => id === key.slice(prefix.length)))
      drafts.delete(key);
}

interface UserQuestionsProps {
  client: SessionClient;
  sessionId: string;
  connected: boolean;
  notice: string | null;
  browserOwners?: readonly string[];
  panelRef?: RefObject<HTMLElement | null>;
  trayRef?: RefObject<HTMLDivElement | null>;
  onQuestionAvailability?(available: boolean): void;
  onOpenBrowser?(ownerId: string): void;
}

export function UserQuestions({
  client,
  sessionId,
  connected,
  notice,
  browserOwners,
  panelRef,
  trayRef,
  onQuestionAvailability,
  onOpenBrowser,
}: UserQuestionsProps) {
  const [questions, setQuestions] = useState<UserQuestion[]>([]);
  const [selected, setSelected] = useState<string | null>(null);
  const [, setDraftVersion] = useState(0);
  const [sending, setSending] = useState(false);
  const [readFailed, setReadFailed] = useState(false);
  const [answerError, setAnswerError] = useState<string | null>(null);
  const panel = useRef<HTMLElement>(null);
  const refresh = useRef<() => void>(() => {});
  const sendingGate = useRef(false);
  const revision = useRef(0);

  useEffect(() => {
    if (!connected) return;
    let disposed = false;
    let reading = false;
    let dirty = false;
    const controller = new AbortController();
    async function read() {
      if (reading) {
        dirty = true;
        return;
      }
      reading = true;
      do {
        dirty = false;
        const started = revision.current;
        try {
          const result = await client.getUserQuestions(sessionId, controller.signal);
          if (!disposed && started === revision.current) {
            discardSettledDrafts(sessionId, result);
            setQuestions(result);
            setReadFailed(false);
          }
        } catch {
          if (!disposed) setReadFailed(true);
        }
      } while (dirty && !disposed);
      reading = false;
    }
    refresh.current = () => {
      void read();
    };
    return () => {
      disposed = true;
      controller.abort();
      refresh.current = () => {};
    };
  }, [client, sessionId, connected]);

  useEffect(() => {
    if (connected && notice !== null) refresh.current();
  }, [connected, notice]);

  const selectedIndex = Math.max(
    0,
    questions.findIndex((item) => item.id === selected),
  );
  const question = questions[selectedIndex];
  const hasQuestion = !!question;
  useEffect(() => {
    onQuestionAvailability?.(hasQuestion);
    return () => onQuestionAvailability?.(false);
  }, [hasQuestion, onQuestionAvailability]);
  const draftKey = question ? `${sessionId}:${question.id}` : "";
  const draft = drafts.get(draftKey) ?? "";
  const move = (offset: number) =>
    setSelected(questions[(selectedIndex + offset + questions.length) % questions.length]!.id);

  async function answer(value: string) {
    if (!question || !connected || sendingGate.current || !value.trim() || value.length > 8000)
      return;
    if (panel.current?.contains(document.activeElement))
      panel.current.focus({ preventScroll: true });
    sendingGate.current = true;
    setSending(true);
    setAnswerError(null);
    try {
      const receipt = await client.answerUserQuestion(sessionId, question.id, value);
      if (receipt?.answer !== value) throw new Error("Invalid answer receipt.");
      revision.current++;
      drafts.delete(draftKey);
      if (panel.current?.contains(document.activeElement)) {
        if (questions.length > 1) panel.current.focus({ preventScroll: true });
        else {
          const chat = panel.current.closest<HTMLElement>("[data-chat-session]");
          if (chat && !chat.hidden)
            chat
              .querySelector<HTMLTextAreaElement>('textarea[aria-label="Message"]')
              ?.focus({ preventScroll: true });
        }
      }
      setQuestions((current) => current.filter((item) => item.id !== question.id));
      setSelected(null);
      refresh.current();
    } catch (failure) {
      if (failure instanceof RequestError && failure.status === 409) {
        setAnswerError("This question is no longer pending.");
      } else {
        setAnswerError("Answer not confirmed.");
      }
      refresh.current();
    } finally {
      sendingGate.current = false;
      setSending(false);
    }
  }

  const open = !!(question || readFailed || answerError);
  const internalTray = useRef<HTMLDivElement>(null);
  const tray = trayRef ?? internalTray;
  useLayoutEffect(() => {
    const host = tray.current!;
    const body = panel.current;
    if (!open || !body) {
      host.style.height = "0px";
      return;
    }
    const measure = () => {
      host.style.height = `${body.offsetHeight}px`;
    };
    measure();
    const observer = new ResizeObserver(measure);
    observer.observe(body);
    return () => observer.disconnect();
  }, [open, tray]);

  return (
    <div ref={tray} class="user-question-tray" data-open={open} inert={!open}>
      {open && (
        <section
          ref={(element) => {
            panel.current = element;
            if (panelRef) panelRef.current = element;
          }}
          class="user-questions"
          aria-label="Pending questions"
          tabIndex={-1}
        >
          {question && (
            <div class="user-question-current" aria-busy={sending}>
              <QuestionPrompt
                key={question.id}
                question={question}
                draft={draft}
                disabled={!connected || sending}
                onDraft={(text) => {
                  updateDraft(draftKey, text);
                  setDraftVersion((version) => version + 1);
                }}
                onAnswer={(text) => void answer(text)}
              />
              {onOpenBrowser && browserOwners?.includes(question.askingSessionId) && (
                <button type="button" onClick={() => onOpenBrowser(question.askingSessionId)}>
                  Open browser
                </button>
              )}
              {questions.length > 1 && (
                <div class="user-question-pages">
                  <button type="button" aria-label="Previous question" onClick={() => move(-1)}>
                    ‹
                  </button>
                  {selectedIndex + 1} / {questions.length}
                  <button type="button" aria-label="Next question" onClick={() => move(1)}>
                    ›
                  </button>
                </div>
              )}
            </div>
          )}
          {readFailed && (
            <div class="user-question-feedback" role="alert">
              Couldn’t load questions.{" "}
              <button type="button" onClick={() => refresh.current()}>
                Retry
              </button>
            </div>
          )}
          {answerError && (
            <div class="user-question-feedback" role="alert">
              {answerError}{" "}
              <button type="button" onClick={() => setAnswerError(null)}>
                Dismiss
              </button>
            </div>
          )}
        </section>
      )}
    </div>
  );
}
