import { render } from "preact";
import { deferred } from "../../support/Deferred.ts";
import { RequestError } from "../../../src/http/RequestError.ts";
import { TranscriptViewport } from "../../../src/chat/transcript/viewport/TranscriptViewport.tsx";
import { ToolInspection } from "../../../src/chat/transcript/tool-calls/inspection/ToolInspection.tsx";
import type { ToolCallTranscript } from "../../../src/sessions/transcript/Messages.ts";
import { startMotionPreference } from "../../../src/preferences/MotionPreference.ts";
import type { SessionClient } from "../../../src/sessions/SessionClient.ts";
import type { UserQuestion } from "../../../src/sessions/inputs/UserQuestion.ts";
import type {
  TranscriptBlock,
  TranscriptRow,
  TranscriptWindow,
} from "../../../src/sessions/transcript/TranscriptProtocol.ts";
import { textRowAndBlock, textWindow } from "../transcript/TranscriptFixtureData.ts";
import "../../../src/base.css";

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
    const { row, block } = textRowAndBlock(index, `Message ${index}`, count);
    rows.push(row);
    blocks.push(block);
  }
  return textWindow(count, rows, blocks);
}

// Only tests of scrolling, follow and paging need a long transcript. Keep it just long enough
// to overflow the viewport used by those tests.
const longHistoryCount = 18;
const tail = history(location.search === "?tall" ? longHistoryCount : 1);
let earlier: TranscriptWindow | undefined;
let questions: UserQuestion[] = [];
let notice = 0;
let heldAnswer: ReturnType<typeof deferred<void>> | null = null;
let holdQuestionReads = false;
const pendingQuestionReads: ReturnType<typeof deferred<UserQuestion[]>>[] = [];
const client = {
  getUserQuestions: async () => {
    if (!holdQuestionReads) return questions;
    const read = deferred<UserQuestion[]>();
    pendingQuestionReads.push(read);
    return read.promise;
  },
  answerUserQuestion: async (_session: string, id: string, answer: string) => {
    Object.assign(window.questionFixture, { lastAnswer: answer, lastAnswerQuestionId: id });
    if (heldAnswer) await heldAnswer.promise;
    questions = questions.filter((question) => question.id !== id);
    return { answer };
  },
} as unknown as SessionClient;

function show(next: UserQuestion[], view: "tail" | "earlier" = "tail") {
  if (view === "earlier") earlier ??= { ...history(longHistoryCount), hasAfter: true };
  questions = next;
  notice++;
  render(
    <>
      <TranscriptViewport
        client={client}
        sessionId="fixture"
        window={view === "earlier" ? earlier! : tail}
        active
        position={undefined}
        target={view === "earlier" ? { kind: "fraction", fraction: 0 } : { kind: "tail" }}
        onPositionChange={() => {}}
        onSeek={(target) => {
          if (view === "earlier" && target.kind === "tail") show(questions);
        }}
        onApplied={() => {}}
        onIncomplete={() => {}}
        validateViewport={() => true}
        questions={{ client, sessionId: "fixture", connected: true, notice: String(notice) }}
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
declare global {
  interface Window {
    questionFixture: {
      show: typeof show;
      showInspection: (transcript: ToolCallTranscript) => void;
      holdAnswer: () => void;
      releaseAnswer: () => void;
      rejectAnswer: () => void;
      holdQuestionReads: () => void;
      releaseQuestionRead: (result: UserQuestion[]) => void;
      pendingQuestionReads: () => number;
      finishQuestionReads: () => void;
      lastAnswer?: string;
      lastAnswerQuestionId?: string;
    };
  }
}

window.questionFixture = {
  show,
  showInspection: (transcript: ToolCallTranscript) => {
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
    heldAnswer = deferred<void>();
  },
  releaseAnswer: () => {
    heldAnswer?.resolve();
    heldAnswer = null;
  },
  rejectAnswer: () => {
    heldAnswer?.reject(new RequestError(409, null));
    heldAnswer = null;
  },
  holdQuestionReads: () => {
    holdQuestionReads = true;
  },
  releaseQuestionRead: (result: UserQuestion[]) => {
    const read = pendingQuestionReads.shift();
    if (!read) throw new Error("No held question read.");
    read.resolve(result);
  },
  pendingQuestionReads: () => pendingQuestionReads.length,
  finishQuestionReads: () => {
    holdQuestionReads = false;
  },
};
