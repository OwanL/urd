import type { ComponentChildren } from "preact";
import { Icon, type IconName } from "../../src/controls/Icon.tsx";
import "../../src/chat/transcript/transcript.css";
import "../../src/chat/transcript/tool-calls/tool-row.css";
import "./turn.css";

export type Moment = "prompt" | "explore" | "test" | "answering" | "answered" | "passed" | "failed";

function Message({ user, children }: { user?: boolean; children: ComponentChildren }) {
  return (
    <div class={`message message-${user ? "user" : "assistant"}`}>
      <div class="message-text">{children}</div>
    </div>
  );
}

function ToolDetail({
  icon,
  title,
  children,
}: {
  icon: IconName;
  title: string;
  children: ComponentChildren;
}) {
  return (
    <details class="reference-tool">
      <summary class="tool-row is-call-row">
        <span class="tool-row-icon" aria-hidden="true">
          <Icon name={icon} />
        </span>
        <span class="tool-row-title">{title}</span>
        <Icon name="chevron" />
      </summary>
      <div class="reference-tool-detail">{children}</div>
    </details>
  );
}

const exploration = [
  ["file-read", "TranscriptNavigationStorage.ts"],
  ["file-read", "useTranscriptNavigation.ts"],
  ["search", "Search: restore saved position"],
] as const;

function Activity({ moment }: { moment: Moment }) {
  const testing = moment !== "explore";
  const returned = moment === "passed" || moment === "failed";
  return (
    <div class="reference-activity">
      <p>I’ll trace how the saved position is restored, then check reopening a chat.</p>
      <ToolDetail
        icon="file-read"
        title={testing ? "Explored 2 files, 1 search" : "Reading TranscriptNavigationStorage.ts"}
      >
        {(testing ? exploration : exploration.slice(0, 1)).map(([icon, text]) => (
          <div class="tool-row" key={text}>
            <span class="tool-row-icon">
              <Icon name={icon} />
            </span>
            <span class="tool-row-detail">{text}</span>
          </div>
        ))}
      </ToolDetail>
      {testing && (
        <>
          <p>
            The saved anchor identifies both the message and the offset within it. A warm tab can
            restore from memory; a cold reopen has to wait for the message to load.
          </p>
          <ToolDetail icon="terminal" title="Ran warm reopen check">
            <pre>{"$ npm test -- warm-reopen\nPASS  restored the saved paragraph"}</pre>
          </ToolDetail>
          <p>
            The warm reopen returned to the saved paragraph. I’ll also check the unloaded case in
            the background.
          </p>
          <ToolDetail
            icon="terminal"
            title={
              moment === "failed"
                ? "Cold reopen failed"
                : moment === "passed"
                  ? "Cold reopen passed"
                  : "Running cold reopen check"
            }
          >
            <pre>
              {returned
                ? moment === "passed"
                  ? "$ npm test -- cold-reopen\nPASS  restored the saved paragraph"
                  : "$ npm test -- cold-reopen\nFAIL  opened at the latest reply"
                : "$ npm test -- cold-reopen\nRunning in background"}
            </pre>
            {returned && <span class="reference-return-time">Returned after the answer</span>}
          </ToolDetail>
        </>
      )}
    </div>
  );
}

export function TextOnlyTurn() {
  return (
    <div class="reference-turn">
      <Message user>What does Urd save when I scroll up?</Message>
      <Message>The message you were reading and your place inside it.</Message>
    </div>
  );
}

export function ReferenceTurn({ moment }: { moment: Moment }) {
  const hasAnswer =
    moment === "answering" || moment === "answered" || moment === "passed" || moment === "failed";
  return (
    <div class="reference-turn">
      <Message user>Can you check that reopening a chat actually keeps my place?</Message>
      {moment === "prompt" && (
        <div class="reference-pending" role="status">
          Thinking…
        </div>
      )}
      {(moment === "explore" || moment === "test") && <Activity moment={moment} />}
      {hasAnswer && (
        <>
          <details class="reference-work">
            <summary>
              Worked for 18s <Icon name="chevron" />
            </summary>
            <Activity moment={moment} />
          </details>
          <Message>
            The warm tab reopened at the exact paragraph I left.
            {moment !== "answering" &&
              " An unloaded tab uses the same saved anchor, so I’d expect it to return there too. I’ve started a separate check for that case."}
          </Message>
        </>
      )}
      {moment === "failed" && (
        <Message>
          <strong>Correction:</strong> the cold reopen opened at the latest reply instead of the
          saved paragraph. Only the warm reopen kept its place.
        </Message>
      )}
    </div>
  );
}
