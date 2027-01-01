import { createContext } from "preact";
import type { SubagentLink } from "../../sessions/SubagentCall.ts";

// A staged destination can be a child, a nested ancestor, or the root chat.
export const OpeningConversationContext = createContext<string | null>(null);

export const SubagentNavigationContext = createContext<((child: SubagentLink) => void) | null>(
  null,
);
