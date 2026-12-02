import { render } from "preact";
import "../../../base.css";
import { TranscriptResourceBudget } from "../../../chat/TranscriptResourceBudget.ts";
import type { TranscriptDisplay } from "../../../chat/transcript/TranscriptDisplay.ts";
import { MarkdownClient } from "../../../markdown-rendering/MarkdownClient.ts";
import { ProviderClient } from "../../../providers/ProviderClient.ts";
import { Workspace } from "../../../workspace/Workspace.tsx";
import { FoldedBody } from "./FoldedBody.tsx";
import { installPreviewServer } from "./PreviewServer.ts";

const root = document.getElementById("app")!;
const owner = "preview.session-fold.v1";
const hasWorkspace = Object.keys(sessionStorage).some((key) => key.startsWith("urd."));
if (hasWorkspace && !sessionStorage.getItem(owner)) {
  root.textContent = "Open this preview on its own loopback port, separate from your workspace.";
} else {
  sessionStorage.setItem(owner, "1");
  installPreviewServer();
  const origin = new URL(location.href);
  const transcript: TranscriptDisplay = {
    MessageBody: FoldedBody,
    client: new MarkdownClient(origin),
    formattedBodies: new TranscriptResourceBudget({
      retained: 24,
      concurrent: 4,
      estimatedBytes: 4 * 1024 * 1024,
    }),
    retainedPieces: 100,
    retainedTabs: 3,
    release: (work) => void work,
  };
  render(<Workspace providerClient={new ProviderClient(origin)} transcript={transcript} />, root);
}
