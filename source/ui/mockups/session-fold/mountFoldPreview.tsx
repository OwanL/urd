import { render, type VNode } from "preact";
import "../../src/base.css";
import { ChatFrame } from "../transcript-fold/ChatFrame.tsx";
import { FoldedBody } from "./FoldedBody.tsx";
import { sessions } from "./Scenario.ts";
import "./fold.css";

export function mountFoldPreview(
  owner: string,
  initialSessionId?: string,
  wrap?: (preview: VNode) => VNode,
) {
  const root = document.getElementById("app")!;
  const hasWorkspace = Object.keys(sessionStorage).some((key) => key.startsWith("urd."));
  if (hasWorkspace && !sessionStorage.getItem(owner)) {
    root.textContent = "Open this preview on its own loopback port, separate from your workspace.";
    return;
  }
  sessionStorage.setItem(owner, "1");
  if (initialSessionId && !location.hash) history.replaceState(null, "", `#${initialSessionId}`);
  const session =
    sessions.find(({ id }) => id === (location.hash.slice(1) || initialSessionId)) ?? sessions[0]!;
  const preview = (
    <ChatFrame busy={false} waiting={false}>
      {session.turns.map((turn) => (
        <FoldedBody key={turn.id} turn={turn} sessionId={session.id} />
      ))}
    </ChatFrame>
  );
  render(wrap ? wrap(preview) : preview, root);
}
