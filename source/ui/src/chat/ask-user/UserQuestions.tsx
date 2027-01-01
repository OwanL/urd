import { useEffect, useLayoutEffect, useRef, useState } from "preact/hooks";
import type { RefObject } from "preact";
import { Icon } from "../../controls/Icon.tsx";
import { RequestError } from "../../http/RequestError.ts";
import { prefersReducedMotion } from "../../preferences/MotionPreference.ts";
import type { SessionClient } from "../../sessions/SessionClient.ts";
import type { UserQuestion } from "../../sessions/inputs/UserQuestion.ts";
import { collapseTiming, liveHeightTiming } from "../transcript/viewport/LiveTranscriptHeight.ts";
import type { ViewportActivity } from "../transcript/viewport/ViewportActivity.ts";
import { QuestionMarkdown } from "./QuestionMarkdown.tsx";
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

export interface UserQuestionsProps {
  client: SessionClient;
  sessionId: string;
  connected: boolean;
  notice: string | null;
  panelRef?: RefObject<HTMLElement | null>;
  focusFrom?: RefObject<HTMLTextAreaElement | null> | undefined;
  onQuestionAvailability?(available: boolean): void;
}

// Only the first question read after a tab switch can take focus, and only
// while the user hasn't started interacting with the composer.
function useInitialAnswerFocus(composer: UserQuestionsProps["focusFrom"], loading: boolean) {
  const source = useRef(composer);
  useLayoutEffect(() => {
    const cancel = () => {
      source.current = undefined;
    };
    if (!loading) return cancel();
    const input = source.current?.current;
    if (!input) return;
    const controller = new AbortController();
    for (const event of ["blur", "pointerdown", "keydown", "input", "compositionstart"])
      input.addEventListener(event, cancel, { signal: controller.signal });
    return () => controller.abort();
  }, [loading]);
  const input = source.current?.current;
  return !!input && input === document.activeElement;
}

export function UserQuestions({
  client,
  sessionId,
  connected,
  notice,
  panelRef,
  focusFrom,
  viewport,
  hidden,
  trayRef,
  followPort,
  releasePreview,
  onQuestionAvailability,
}: UserQuestionsProps & {
  viewport?: ViewportActivity | undefined;
  hidden?: boolean;
  followPort?: HTMLElement | null;
  releasePreview?: () => void;
  trayRef?: RefObject<HTMLDivElement | null>;
}) {
  const [loaded, setQuestions] = useState<UserQuestion[] | null>(null);
  const questions = loaded ?? [];
  const [selected, setSelected] = useState<string | null>(null);
  const [, setDraftVersion] = useState(0);
  const [sending, setSending] = useState(false);
  const [readFailed, setReadFailed] = useState(false);
  const focusAnswer = useInitialAnswerFocus(focusFrom, connected && loaded === null && !readFailed);
  const [answerError, setAnswerError] = useState<{ key: string; message: string } | null>(null);
  const panel = useRef<HTMLElement>(null);
  const [dismissal, setDismissal] = useState<{ prompt: UserQuestion; height: number } | null>(null);
  const currentQuestionId = useRef<string | null>(null);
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
            setAnswerError((current) =>
              current?.key.startsWith(`${sessionId}:`) &&
              !result.some(({ id }) => `${sessionId}:${id}` === current.key)
                ? null
                : current,
            );
            setReadFailed(false);
          }
        } catch {
          if (!disposed && started === revision.current) setReadFailed(true);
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
  currentQuestionId.current = question?.id ?? null;
  const hasQuestion = !!question;
  useEffect(() => {
    onQuestionAvailability?.(hasQuestion);
    return () => onQuestionAvailability?.(false);
  }, [hasQuestion, onQuestionAvailability]);
  const draftKey = question ? `${sessionId}:${question.id}` : "";
  const draft = drafts.get(draftKey) ?? "";
  const visibleAnswerError = answerError?.key === draftKey ? answerError.message : null;
  const move = (offset: number) => {
    const next = questions[(selectedIndex + offset + questions.length) % questions.length]!;
    currentQuestionId.current = next.id;
    setSelected(next.id);
  };

  async function answer(value: string, fromTouch: boolean) {
    if (!question || !connected || sendingGate.current || !value.trim() || value.length > 8000)
      return;
    const questionId = question.id;
    if (panel.current?.contains(document.activeElement))
      panel.current.focus({ preventScroll: true });
    sendingGate.current = true;
    revision.current++;
    setSending(true);
    setAnswerError((current) => (current?.key === draftKey ? null : current));
    try {
      const receipt = await client.answerUserQuestion(sessionId, questionId, value);
      if (receipt?.answer !== value) throw new Error("Invalid answer receipt.");
      drafts.delete(draftKey);
      const stillSelected = currentQuestionId.current === questionId;
      if (stillSelected && panel.current?.contains(document.activeElement)) {
        if (questions.length > 1) panel.current.focus({ preventScroll: true });
        else if (!fromTouch) {
          const chat = panel.current.closest<HTMLElement>("[data-chat-session]");
          if (chat && !chat.hidden)
            chat
              .querySelector<HTMLTextAreaElement>('textarea[aria-label="Message"]')
              ?.focus({ preventScroll: true });
        }
      }
      if (stillSelected && questions.length === 1 && !readFailed && !prefersReducedMotion()) {
        const height = trayRef?.current?.getBoundingClientRect().height;
        if (height) setDismissal({ prompt: question, height });
      }
      setQuestions((current) => current?.filter((item) => item.id !== questionId) ?? null);
      if (stillSelected) setSelected(null);
    } catch (failure) {
      const message =
        failure instanceof RequestError && failure.status === 409
          ? "This question is no longer pending."
          : "Answer not confirmed.";
      setAnswerError({ key: draftKey, message });
    } finally {
      revision.current++;
      refresh.current();
      sendingGate.current = false;
      setSending(false);
    }
  }

  const open = !!(question || readFailed || visibleAnswerError);

  // Drop controls immediately on confirmation. Only the inert title remains
  // while the tray gives its measured space back to the transcript.
  useLayoutEffect(() => {
    if (!dismissal) return;
    const tray = trayRef?.current;
    const finish = () => setDismissal(null);
    if (open || hidden || !tray || prefersReducedMotion()) return finish();
    const animation = tray.animate(
      [
        { height: `${dismissal.height}px`, opacity: 1, overflow: "clip" },
        { height: "0px", opacity: 0, overflow: "clip" },
      ],
      { ...collapseTiming, fill: "both" },
    );
    animation.onfinish = finish;
    const preference = new MutationObserver(() => {
      if (prefersReducedMotion()) finish();
    });
    preference.observe(document.documentElement, { attributeFilter: ["data-reduced-motion"] });
    return () => {
      preference.disconnect();
      animation.onfinish = null;
      animation.cancel();
    };
  }, [dismissal, open, hidden, trayRef]);

  // Only grow an incoming question, not an initial read, page change or return to the tail.
  const empty = loaded !== null && !open;
  const wasEmpty = useRef(false);
  useLayoutEffect(() => {
    const arriving = wasEmpty.current && hasQuestion;
    wasEmpty.current = empty;
    const tray = trayRef?.current;
    if (!open || !tray || tray.hidden) return;
    releasePreview?.();
    if (!arriving || !followPort || prefersReducedMotion()) return;

    // Start where the outgoing preview ended. Keyboard focus exposes the full editor.
    const { height, top } = tray.getBoundingClientRect();
    const bottom = followPort.getBoundingClientRect().bottom;
    const visible = Math.max(0, bottom - top);
    if (visible >= height) return;
    const animation = tray.animate(
      [
        { height: `${visible}px`, overflow: "clip" },
        { height: `${height}px`, overflow: "clip" },
      ],
      liveHeightTiming,
    );
    const settle = () => animation.cancel();
    tray.addEventListener("focusin", settle, { once: true });
    return () => {
      tray.removeEventListener("focusin", settle);
      settle();
    };
  }, [empty, open, hasQuestion, followPort, trayRef, hidden, releasePreview]);

  return (
    <div ref={trayRef ?? null} class="user-question-tray" hidden={hidden || (!open && !dismissal)}>
      {!open && dismissal && (
        <div class="user-question-current" inert aria-hidden="true">
          <Icon name="question" />
          <div class="user-question-text">
            <QuestionMarkdown
              text={dismissal.prompt.question}
              blocks={dismissal.prompt.questionMarkdown}
            />
          </div>
        </div>
      )}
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
              <Icon name="question" />
              <QuestionPrompt
                key={question.id}
                question={question}
                viewport={viewport}
                draft={draft}
                focusOnMount={focusAnswer && !hidden}
                disabled={!connected || sending}
                onDraft={(text) => {
                  updateDraft(draftKey, text);
                  setDraftVersion((version) => version + 1);
                }}
                onAnswer={(text, fromTouch) => void answer(text, fromTouch)}
              />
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
          {visibleAnswerError && (
            <div class="user-question-feedback" role="alert">
              {visibleAnswerError}{" "}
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
