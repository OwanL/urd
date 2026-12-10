import type { TranscriptMarkdown } from "../transcript/TranscriptProtocol.ts";

export interface UserQuestion {
  id: string;
  askingSessionId: string;
  question: string;
  context: string | null;
  answers: string[];
  questionMarkdown?: readonly TranscriptMarkdown[] | null;
  contextMarkdown?: readonly TranscriptMarkdown[] | null;
  answersMarkdown?: readonly (readonly TranscriptMarkdown[] | null)[];
  sourceTitle: string | null;
  background: boolean;
}
