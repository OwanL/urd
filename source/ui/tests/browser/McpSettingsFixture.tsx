import { render } from "preact";
import { McpSettings } from "../../mcp/McpSettings.tsx";
import { useMcpSettings } from "../../mcp/useMcpSettings.ts";

function McpSettingsFixture() {
  const state = useMcpSettings(true);
  return <McpSettings state={state} />;
}

render(<McpSettingsFixture />, document.body);
