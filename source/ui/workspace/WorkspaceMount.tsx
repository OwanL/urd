import { render } from "preact";
import { useCallback, useState } from "preact/hooks";
import { Workspace } from "./Workspace.tsx";
import { SetupDialog, type SetupState } from "../setup/SetupDialog.tsx";
import { ProviderClient } from "../providers/ProviderClient.ts";

export function mountWorkspace(root: HTMLElement) {
  const providerClient = new ProviderClient(new URL(location.href));
  function Application() {
    const [setup, setSetup] = useState<SetupState>("checking");
    const [profileConfigurationRevision, setProfileConfigurationRevision] = useState(0);
    const notifyProfileConfigurationChanged = useCallback(
      () => setProfileConfigurationRevision((revision) => revision + 1),
      [],
    );
    return (
      <>
        <Workspace
          providerClient={providerClient}
          setup={setup}
          profileConfigurationRevision={profileConfigurationRevision}
          onProfileConfigurationChanged={notifyProfileConfigurationChanged}
        />
        <SetupDialog
          providerClient={providerClient}
          state={setup}
          onStateChange={setSetup}
          profileConfigurationRevision={profileConfigurationRevision}
        />
      </>
    );
  }
  render(<Application />, root);
}
