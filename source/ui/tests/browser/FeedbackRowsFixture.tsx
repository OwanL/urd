import { render } from "preact";
import { useState } from "preact/hooks";
import "../../base.css";
import { ProviderSettingsFeedback } from "../../providers/settings/ProviderSettingsFeedback.tsx";
import type { ProviderSettingsState } from "../../providers/settings/useProviderSettings.ts";
import { ErrorRow } from "../../controls/ErrorRow.tsx";

function Fixture() {
  const [outcome, setOutcome] = useState<"uncertain" | "rejected">("uncertain");
  const state = {
    pending: null,
    notice: { operation: "add", outcome },
    uncertain: outcome === "uncertain",
    connectionsReloadedAfterUncertainty: outcome === "uncertain",
    errors: {},
    actions: { allowNewCommands: () => setOutcome("rejected") },
  } as unknown as ProviderSettingsState;
  return (
    <main class="provider-settings">
      <ProviderSettingsFeedback state={state} />
      <ErrorRow class="workspace-error">
        Open failed. <button type="button">Retry</button>
      </ErrorRow>
    </main>
  );
}

render(<Fixture />, document.body);
