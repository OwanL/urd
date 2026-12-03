import { render } from "preact";
import { useState } from "preact/hooks";
import { Workspace } from "./Workspace.tsx";
import { SetupDialog, type SetupState } from "../setup/SetupDialog.tsx";
import { ProviderClient } from "../providers/ProviderClient.ts";

export function mountWorkspace(root: HTMLElement) {
  const providerClient = new ProviderClient(new URL(location.href));
  function Application() {
    const [setup, setSetup] = useState<SetupState>("checking");
    return (
      <>
        <Workspace providerClient={providerClient} setup={setup} />
        <SetupDialog providerClient={providerClient} state={setup} onStateChange={setSetup} />
      </>
    );
  }
  render(<Application />, root);
}
