import type { TranscriptMarkdown } from "../transcript/TranscriptProtocol.ts";

export interface UserQuestionContextImage {
  key: string;
  byteLength: number;
  width: number;
  height: number;
}

export interface UserQuestion {
  id: string;
  askingSessionId: string;
  question: string;
  context: string | null;
  answers: string[];
  questionMarkdown?: readonly TranscriptMarkdown[] | null;
  contextMarkdown?: readonly TranscriptMarkdown[] | null;
  contextImages?: readonly UserQuestionContextImage[];
  answersMarkdown?: readonly (readonly TranscriptMarkdown[] | null)[];
  sourceTitle: string | null;
  background: boolean;
}
