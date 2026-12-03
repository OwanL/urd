import "./base.css";
import { startMotionPreference } from "./preferences/MotionPreference.ts";
import { mountWorkspace } from "./workspace/WorkspaceMount.tsx";

const root = document.getElementById("app");
if (!root) throw new Error("Missing application root.");
startMotionPreference();
const limits = { retainedPieces: 256, retainedTabs: 3 };
const origin = new URL(location.href);
if (origin.searchParams.get("transcript") === "simple") {
  const [{ TranscriptViewport }, { createTranscriptSync }] = await Promise.all([
    import("./chat/transcript-viewport/TranscriptViewport.tsx"),
    import("./sessions/transcript/TranscriptSync.ts"),
  ]);
  mountWorkspace(root, limits, {
    Transcript: TranscriptViewport,
    sync: createTranscriptSync(origin),
  });
} else mountWorkspace(root, limits);
