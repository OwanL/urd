import { render } from "preact";
import { UsageControl } from "../../usage/UsageControl.tsx";
import "../../base.css";

const sessionId = "00000000-0000-0000-0000-000000000001";

render(
  <main style={{ position: "fixed", bottom: 30, right: 30 }}>
    <UsageControl label="Session" sessionId={sessionId} active refreshKey={0} />
  </main>,
  document.body,
);
