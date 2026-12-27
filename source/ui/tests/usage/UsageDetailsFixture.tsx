import { render } from "preact";
import { startMotionPreference } from "../../src/preferences/MotionPreference.ts";
import { UsageControl } from "../../src/usage/UsageControl.tsx";
import { UsageOverview } from "../../src/usage/UsageOverview.tsx";
import "../../src/base.css";

const sessionId = "10000000-0000-0000-0000-000000000001";

startMotionPreference();
render(
  <main style={{ position: "fixed", bottom: "24px", right: "24px" }}>
    {new URLSearchParams(location.search).has("overview") ? (
      <UsageOverview active refreshKey={0} />
    ) : (
      <UsageControl label="Session" sessionId={sessionId} active refreshKey={0} />
    )}
  </main>,
  document.body,
);
