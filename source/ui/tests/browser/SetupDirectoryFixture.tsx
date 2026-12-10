import { render } from "preact";
import { useMemo, useState } from "preact/hooks";
import "../../base.css";
import { ProviderClient } from "../../providers/ProviderClient.ts";
import { SetupDialog, type SetupState } from "../../setup/SetupDialog.tsx";

function Fixture() {
  const [state, setState] = useState<SetupState>("checking");
  const client = useMemo(() => new ProviderClient(new URL(window.location.href)), []);
  return <SetupDialog providerClient={client} state={state} onStateChange={setState} />;
}

render(<Fixture />, document.body);
