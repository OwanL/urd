import { render } from "preact";
import { McpSettings } from "../../src/mcp/McpSettings.tsx";
import { useMcpSettings } from "../../src/mcp/useMcpSettings.ts";

function McpSettingsFixture() {
  const state = useMcpSettings(true);
  return <McpSettings state={state} />;
}

render(<McpSettingsFixture />, document.body);
