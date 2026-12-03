import { render } from "preact";
import { UserQuestions } from "../../chat/ask-user/UserQuestions.tsx";
import { CompactionMarker } from "../../chat/transcript/CompactionMarker.tsx";
import type { SessionClient } from "../../sessions/SessionClient.ts";
import type { UserQuestion } from "../../sessions/inputs/UserQuestion.ts";

let questions: UserQuestion[] = [
  {
    id: "choice",
    askingSessionId: "fixture",
    question: "Choose an answer",
    context: null,
    answers: ["Choice A", "Choice B"],
    sourceTitle: null,
    background: false,
  },
  {
    id: "custom",
    askingSessionId: "fixture",
    question: "Write an answer",
    context: null,
    answers: ["Suggested"],
    sourceTitle: null,
    background: false,
  },
];
let notice = 0;
const answers: string[] = [];
const client = {
  getUserQuestions: async () => questions,
  answerUserQuestion: async (_sessionId: string, id: string, answer: string) => {
    answers.push(`${id}:${answer}`);
    document.querySelector("#answers")!.textContent = answers.join("|");
    questions = questions.filter((question) => question.id !== id);
    return { answer };
  },
  getCompactionSummary: async () => ({
    id: "compact-entry",
    summary: "Earlier discussion established the required behavior.",
    createdAt: "2026-12-04T00:00:00Z",
  }),
} as unknown as SessionClient;

function showQuestions(next: UserQuestion[]) {
  questions = next;
  notice++;
  render(
    <>
      <UserQuestions client={client} sessionId="fixture" connected notice={String(notice)} />
      <output id="answers" aria-label="Answers">
        {answers.join("|")}
      </output>
    </>,
    document.querySelector("#questions")!,
  );
}

render(
  <CompactionMarker
    client={client}
    sessionId="fixture"
    entry={{
      executionId: "execution",
      entryId: "compact-entry",
      kind: "compaction",
      historyRevision: 7,
    }}
    compaction={{
      reason: "manual",
      estimatedContextTokensBefore: 20_000,
      estimatedContextTokensAfter: 5_000,
    }}
  />,
  document.querySelector("#compaction")!,
);
showQuestions(questions);
Object.assign(window, { showQuestions });
