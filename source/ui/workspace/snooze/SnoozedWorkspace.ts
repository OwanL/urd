import { newChat } from "../../chat/ChatState.ts";
import type { WorkspaceState } from "../WorkspaceState.ts";
import type { SnoozedChat } from "./SnoozeClient.ts";

// Retain hidden tabs in local order; hiding is not the destructive session-removal path.
export function rememberSnoozedChats(
  state: WorkspaceState,
  snoozed: readonly SnoozedChat[],
  isClosed: (id: string) => boolean,
): WorkspaceState {
  const knownTabs = new Set(state.tabs);
  const missing = snoozed.filter(
    ({ sessionId }) => !knownTabs.has(sessionId) && !isClosed(sessionId),
  );
  if (!missing.length) return state;

  const chats = { ...state.chats };
  for (const { sessionId, title } of missing) {
    chats[sessionId] ??= title
      ? { ...newChat(null), title, titleProvenance: "generated" }
      : newChat(null);
  }
  return {
    ...state,
    chats,
    tabs: [...state.tabs, ...missing.map((chat) => chat.sessionId)],
  };
}
