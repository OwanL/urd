import "./base.css";
import { startMotionPreference } from "./preferences/MotionPreference.ts";
import { mountWorkspace } from "./workspace/WorkspaceMount.tsx";

const root = document.getElementById("app");
if (!root) throw new Error("Missing application root.");
startMotionPreference();
mountWorkspace(root, { retainedPieces: 256, retainedTabs: 3 });
