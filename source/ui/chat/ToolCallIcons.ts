import type { IconName } from "../controls/Icon.tsx";
import type { ToolCallLabel } from "../sessions/transcript/Messages.ts";

export type ToolCallKind = ToolCallLabel["icon"] | "subagent" | "askUser";

export const toolCallIcons = {
  terminal: { name: "terminal", label: "Terminal" },
  read: { name: "file-read", label: "Read file" },
  skill: { name: "book-open", label: "Load skill" },
  write: { name: "file-write", label: "Write file" },
  edit: { name: "edit", label: "Edit file" },
  browser: { name: "browser", label: "Browser" },
  webRead: { name: "web-article", label: "Read web page" },
  webSearch: { name: "search", label: "Web search" },
  listPending: { name: "list", label: "List pending calls" },
  cancelPending: { name: "cancel", label: "Cancel pending calls" },
  listAgents: { name: "agent-list", label: "List agents" },
  subagent: { name: "subagents", label: "Subagent" },
  askUser: { name: "question", label: "Question" },
  askAgent: { name: "ask", label: "Ask agent" },
  answerAgent: { name: "return", label: "Answer agent" },
  generic: { name: "tool", label: "Tool" },
} as const satisfies Record<ToolCallKind, { name: IconName; label: string }>;

export function toolCallKind(
  name: string | null | undefined,
  projected?: ToolCallLabel["icon"],
): ToolCallKind {
  if (projected && projected !== "generic" && projected in toolCallIcons) return projected;
  switch (name) {
    case "bash":
    case "shell":
      return "terminal";
    case "read":
    case "Read":
    case "read_file":
      return "read";
    case "write":
    case "Write":
    case "write_file":
      return "write";
    case "edit":
    case "Edit":
    case "replace":
      return "edit";
    case "browser":
      return "browser";
    case "web_read":
      return "webRead";
    case "web_search":
      return "webSearch";
    case "list_pending_calls":
      return "listPending";
    case "cancel_pending_calls":
      return "cancelPending";
    case "list_agents":
      return "listAgents";
    case "subagent":
    case "subagent_silent":
      return "subagent";
    case "ask_user":
      return "askUser";
    case "ask_agent":
      return "askAgent";
    case "answer_agent":
      return "answerAgent";
    default:
      return projected ?? "generic";
  }
}
