import { render } from "preact";
import "../../../base.css";
import { startMotionPreference } from "../../../preferences/MotionPreference.ts";
import { ProviderClient } from "../../../providers/ProviderClient.ts";
import { Workspace } from "../../../workspace/Workspace.tsx";
import { installPreviewServer } from "../session-fold/PreviewServer.ts";
import { sessions } from "../session-fold/Scenario.ts";
import { installMotionStudies } from "./motion.ts";

const root = document.getElementById("app")!;
const owner = "preview.workspace-tabs.v1";
if (
  Object.keys(sessionStorage).some((key) => key.startsWith("urd.")) &&
  !sessionStorage.getItem(owner)
) {
  root.textContent = "Open this preview on its own loopback port, separate from your workspace.";
} else {
  // Reset only this preview's browser-session state so reloading restores the fixtures.
  for (const key of Object.keys(sessionStorage))
    if (key.startsWith("urd.")) sessionStorage.removeItem(key);
  sessionStorage.setItem(owner, "1");
  installPreviewServer({
    tabs: [
      ...sessions,
      {
        id: "7c5a8a11-765d-4e45-a912-000000000003",
        title: "Planning the next milestone",
        turns: [
          {
            id: "milestone",
            prompt: "What should we finish before sharing the preview?",
            answer:
              "Start with the tab strip. Check closing an inactive tab, switching with the keyboard, and turning reduced motion on. Then share the preview for feedback.",
            duration: "12s",
            startedAt: "2026-12-01T10:00:00Z",
            work: [],
          },
        ],
      },
    ],
  });
  startMotionPreference();
  installMotionStudies(root);
  render(<Workspace providerClient={new ProviderClient(new URL(location.href))} />, root);
}
