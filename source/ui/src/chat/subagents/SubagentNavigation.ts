import { createContext } from "preact";
import type { SubagentLink } from "../../sessions/SubagentCall.ts";

export const SubagentNavigationContext = createContext<((child: SubagentLink) => void) | null>(
  null,
);
