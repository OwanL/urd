import { createRef, render } from "preact";
import { UserQuestions } from "../../chat/ask-user/UserQuestions.tsx";
import { TranscriptViewport } from "../../chat/transcript/TranscriptViewport.tsx";
import { ToolInspection } from "../../chat/transcript/tool-calls/ToolInspection.tsx";
import type { ToolCallTranscript } from "../../sessions/transcript/Messages.ts";
import { startMotionPreference } from "../../preferences/MotionPreference.ts";
import type { SessionClient } from "../../sessions/SessionClient.ts";
import type { UserQuestion } from "../../sessions/inputs/UserQuestion.ts";
import type {
  TranscriptBlock,
  TranscriptRow,
  TranscriptWindow,
} from "../../sessions/transcript/TranscriptProtocol.ts";
import "../../base.css";

const root = document.createElement("main");
document.body.append(root);
document.head.insertAdjacentHTML(
  "beforeend",
  `<style>
    main { height: 100%; width: min(100%, 760px); display: flex; flex-direction: column; }
    .transcript-block { min-height: 40px; }
    #composer { flex: none; height: 56px; }
  </style>`,
);

function history(count: number): TranscriptWindow {
  const rows: TranscriptRow[] = [];
  const blocks: TranscriptBlock[] = [];
  for (let index = 0; index < count; index++) {
    const id = `row-${index}`;
    const text = `Message ${index}`;
    const source = { start: 0, end: text.length };
    rows.push({
      entryOrder: index,
      entry: {
        entry: { executionId: "run", entryId: id, kind: "text", historyRevision: count },
        text: null,
        tool: null,
        createdAt: null,
      },
      toolLabel: null,
      child: null,
      fold: null,
      managedImages: [],
    });
    blocks.push({
      id,
      entryOrder: index,
      contentStamp: id,
      kind: "text",
      markdown: {
        id,
        representationVersion: 1,
        identity: { entryId: id, messageId: id, entryOrder: index },
        order: 0,
        kind: "markdown",
        source,
        contentStamp: id,
        geometry: { textUtf8Bytes: text.length, lineBreaks: 0 },
        contexts: [{ kind: "paragraph", sourceStart: 0 }],
        text: [{ context: 1, kind: "text", text, source }],
        values: [],
      },
    });
  }
  return {
    state: {
      sessionId: "fixture",
      historyRevision: count,
      positionVersion: count,
      entryCount: count,
      totalWeight: count * 256,
    },
    formatterVersion: 1,
    rows,
    blocks,
    hasBefore: false,
    hasAfter: false,
    anchor: null,
    beforeCursor: null,
    afterCursor: null,
  };
}

const questionTray = createRef<HTMLDivElement>();
const tall = history(26);
const short = history(1);
let questions: UserQuestion[] = [];
let notice = 0;
let releaseAnswer: (() => void) | null = null;
let holdAnswer = false;
const client = {
  getUserQuestions: async () => questions,
  answerUserQuestion: async (_session: string, id: string, answer: string) => {
    Object.assign(window, { lastAnswer: answer });
    if (holdAnswer)
      await new Promise<void>((resolve) => {
        releaseAnswer = resolve;
      });
    questions = questions.filter((question) => question.id !== id);
    return { answer };
  },
} as unknown as SessionClient;

function show(next: UserQuestion[], height: "tall" | "short" = "tall") {
  questions = next;
  notice++;
  render(
    <>
      <TranscriptViewport
        key={height}
        client={client}
        sessionId="fixture"
        window={height === "tall" ? tall : short}
        active
        position={undefined}
        target={{ kind: "tail" }}
        onPositionChange={() => {}}
        onSeek={() => {}}
        onApplied={() => {}}
        onIncomplete={() => {}}
        validateViewport={() => true}
        bottomDock={questionTray}
      />
      <UserQuestions
        client={client}
        sessionId="fixture"
        connected
        notice={String(notice)}
        trayRef={questionTray}
      />
      <div id="composer">
        <textarea aria-label="Message" />
        <button type="button">Other control</button>
      </div>
    </>,
    root,
  );
}
root.dataset.chatSession = "fixture";
startMotionPreference();
show([]);
Object.assign(window, {
  showQuestions: show,
  showQuestionInspection: (transcript: ToolCallTranscript) => {
    const identity = {
      id: 1,
      returned: true,
      requestId: "request",
      callId: "call",
      historyRevision: 1,
      payloadFinished: true,
      resultStamp: "done",
    };
    render(
      <ToolInspection
        client={client}
        sessionId="fixture"
        active={{
          ...identity,
          anchor: document.body,
          label: "Question",
          iconName: "terminal",
          toolName: "ask_user",
          target: null,
          status: "completed",
          elapsedMs: null,
          touchOpen: false,
          focusOpen: false,
        }}
        shownPreview={{ ...identity, state: "ready", transcript }}
        onFocusIn={() => {}}
        onFocusOut={() => {}}
      />,
      root,
    );
  },
  holdAnswer: () => {
    holdAnswer = true;
  },
  releaseAnswer: () => {
    holdAnswer = false;
    releaseAnswer?.();
  },
});
