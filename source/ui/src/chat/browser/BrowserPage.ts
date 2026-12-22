import { requestJson } from "../../http/Requests.ts";

export interface BrowserPage {
  id: string;
  ownerId: string;
  title: string;
  url: string;
  active: boolean;
  loginPrompt?: { id: string; kind: "save" | "fill"; origin: string } | null;
}

export type BrowserPageCommand =
  | { type: "resize"; width: number; height: number }
  | { type: "click"; x: number; y: number }
  | { type: "pointer"; phase: "down" | "move" | "up"; x: number; y: number }
  | { type: "pointer"; phase: "cancel" }
  | { type: "wheel"; dx: number; dy: number; x: number; y: number }
  | { type: "history"; direction: "back" | "forward" }
  | { type: "key"; key: string }
  | { type: "text"; text: string }
  | { type: "copy"; requestId: number }
  | { type: "audio"; requestId: number; enabled: boolean };

export interface BrowserCopyReply {
  type: "copy";
  requestId: number;
  text: string | null;
}

export interface BrowserAudioPacket {
  requestId: number;
  samples: Uint8Array;
}

export interface BrowserAudioReply {
  type: "audio";
  requestId: number;
  error: true;
}

export type BrowserPageControlReply = BrowserCopyReply | BrowserAudioReply;

export const maxBrowserRequestId = 0x7fffffff;

// Tab labels fall back to the page's host until the agent sets a title.
export function pageTitle(page: BrowserPage): string {
  if (page.title) return page.title;
  try {
    return new URL(page.url).hostname || page.url || page.id;
  } catch {
    return page.url || page.id;
  }
}

interface BrowserPages {
  pages: readonly BrowserPage[];
  savedLogins?: boolean;
}

export function readBrowserPages(sessionId: string, signal: AbortSignal): Promise<BrowserPages> {
  return requestJson(browserPagesUrl(sessionId), "GET", undefined, signal);
}

export function browserPagesUrl(sessionId: string, path = ""): URL {
  return new URL(`/api/sessions/${encodeURIComponent(sessionId)}/browser${path}`, location.origin);
}
