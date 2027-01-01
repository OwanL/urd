import { useId, useLayoutEffect, useRef, useState } from "preact/hooks";
import { Icon } from "../../controls/Icon.tsx";
import { usesTouchInput } from "../../controls/input/TouchInput.ts";
import type { UserQuestion } from "../../sessions/inputs/UserQuestion.ts";
import { useTextComposition } from "../../controls/input/useTextComposition.ts";
import type { ViewportActivity } from "../transcript/viewport/ViewportActivity.ts";
import { QuestionMarkdown } from "./QuestionMarkdown.tsx";

interface QuestionPromptProps {
  question: UserQuestion;
  viewport: ViewportActivity | undefined;
  draft: string;
  focusOnMount: boolean;
  disabled: boolean;
  onDraft: (text: string) => void;
  onAnswer: (answer: string, fromTouch: boolean) => void;
}

export function QuestionPrompt({
  question,
  viewport,
  draft,
  focusOnMount,
  disabled,
  onDraft,
  onAnswer,
}: QuestionPromptProps) {
  const [editing, setEditing] = useState(focusOnMount || Boolean(draft));
  const customButton = useRef<HTMLButtonElement>(null);
  const field = useRef<HTMLTextAreaElement>(null);
  const focusEditor = useRef(focusOnMount);
  const { isComposing, ...compositionEvents } = useTextComposition();
  const editorId = useId();
  const hasChoices = question.answers.length > 0;
  const context = question.context?.trim();
  const showEditor = !hasChoices || editing;
  const canSubmit = !disabled && Boolean(draft.trim());

  function submitDraft() {
    if (canSubmit) onAnswer(draft, usesTouchInput());
  }

  useLayoutEffect(() => {
    if (editing && focusEditor.current) {
      field.current?.focus({ preventScroll: true });
      field.current?.scrollIntoView({ block: "nearest" });
    }
    focusEditor.current = false;
  }, [editing]);

  return (
    <>
      <div class="user-question-line">
        <div class="user-question-heading">
          <div class="user-question-title">
            <div class="user-question-text">
              <QuestionMarkdown
                pending
                text={question.question}
                blocks={question.questionMarkdown}
              />
            </div>
            {question.sourceTitle && (
              <span class="user-question-source">
                <Icon name="subagents" />
                <span>{question.sourceTitle}</span>
              </span>
            )}
          </div>
          {context && (
            <div class="user-question-context">
              <QuestionMarkdown
                pending
                text={context}
                blocks={question.contextMarkdown}
                contextQuestion={question}
                viewport={viewport}
              />
            </div>
          )}
        </div>
        {hasChoices && (
          <div class="user-question-options">
            {question.answers.map((option, index) => (
              <button
                key={option}
                type="button"
                disabled={disabled}
                onClick={(event) => onAnswer(option, usesTouchInput(event))}
              >
                <QuestionMarkdown text={option} blocks={question.answersMarkdown?.[index]} inline />
              </button>
            ))}
            <button
              ref={customButton}
              class="user-question-other"
              type="button"
              aria-label="Other answer"
              aria-expanded={editing}
              aria-controls={editing ? editorId : undefined}
              onClick={() => {
                focusEditor.current = !editing;
                setEditing(!editing);
              }}
            >
              Other…
            </button>
          </div>
        )}
      </div>
      {showEditor && (
        <form
          id={editorId}
          class="user-question-form"
          onSubmit={(event) => {
            event.preventDefault();
            submitDraft();
          }}
        >
          <textarea
            ref={field}
            aria-label="Custom answer"
            aria-keyshortcuts="Enter"
            enterkeyhint="send"
            title="Enter to send · Shift+Enter for a new line"
            placeholder="Custom answer"
            rows={1}
            maxLength={8000}
            value={draft}
            onInput={(event) => onDraft(event.currentTarget.value)}
            {...compositionEvents}
            onKeyDown={(event) => {
              if (isComposing(event)) return;
              if (event.key === "Enter" && !event.shiftKey) {
                event.preventDefault();
                if (!event.repeat) submitDraft();
              } else if (event.key === "Escape" && hasChoices) {
                event.stopPropagation();
                setEditing(false);
                customButton.current?.focus({ preventScroll: true });
              }
            }}
          />
        </form>
      )}
    </>
  );
}
