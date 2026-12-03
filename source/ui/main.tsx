import "./base.css";
import { startMotionPreference } from "./preferences/MotionPreference.ts";
import { mountWorkspace } from "./workspace/WorkspaceMount.tsx";

const root = document.getElementById("app");
if (!root) throw new Error("Missing application root.");
startMotionPreference();
const limits = { retainedPieces: 256, retainedTabs: 3 };
const origin = new URL(location.href);
const mode = origin.searchParams.get("transcript");
if (mode === "simple" || mode === "projected") {
  const [{ ProjectedTranscript }, sync] = await Promise.all([
    import("./chat/projected-transcript/ProjectedTranscript.tsx"),
    mode === "simple"
      ? import("./sessions/transcript/SimpleTranscriptSync.ts").then(
          ({ createSimpleTranscriptSync }) => createSimpleTranscriptSync(origin),
        )
      : import("./sessions/transcript/ProjectedTranscriptSync.ts").then(
          ({ createProjectedTranscriptSync }) => createProjectedTranscriptSync(origin),
        ),
  ]);
  mountWorkspace(root, limits, {
    Transcript: ProjectedTranscript,
    sync,
    ...(mode === "simple" ? { simple: true } : {}),
  });
} else mountWorkspace(root, limits);
