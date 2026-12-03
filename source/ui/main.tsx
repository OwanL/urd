import "./base.css";
import { startMotionPreference } from "./preferences/MotionPreference.ts";
import { mountWorkspace } from "./workspace/WorkspaceMount.tsx";

const root = document.getElementById("app");
if (!root) throw new Error("Missing application root.");
startMotionPreference();
const limits = { retainedPieces: 256, retainedTabs: 3 };
if (new URL(location.href).searchParams.get("transcript") === "projected") {
  const [{ ProjectedTranscript }, { createProjectedTranscriptSync }] = await Promise.all([
    import("./chat/projected-transcript/ProjectedTranscript.tsx"),
    import("./sessions/transcript/ProjectedTranscriptSync.ts"),
  ]);
  mountWorkspace(root, limits, {
    Transcript: ProjectedTranscript,
    sync: createProjectedTranscriptSync(new URL(location.href)),
  });
} else mountWorkspace(root, limits);
