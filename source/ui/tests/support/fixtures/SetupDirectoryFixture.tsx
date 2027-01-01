import { render } from "preact";
import { useEffect, useMemo, useState } from "preact/hooks";
import "../../../src/base.css";
import { ProviderClient } from "../../../src/providers/ProviderClient.ts";
import { SetupDialog, type SetupState } from "../../../src/setup/SetupDialog.tsx";

function Fixture() {
  const [state, setState] = useState<SetupState>("checking");
  const [profileConfigurationRevision, setProfileConfigurationRevision] = useState(0);
  const client = useMemo(() => new ProviderClient(new URL(window.location.href)), []);
  useEffect(() => {
    const changed = () => setProfileConfigurationRevision((revision) => revision + 1);
    window.addEventListener("test-profile-configuration-changed", changed);
    return () => window.removeEventListener("test-profile-configuration-changed", changed);
  }, []);
  return (
    <SetupDialog
      providerClient={client}
      state={state}
      onStateChange={setState}
      profileConfigurationRevision={profileConfigurationRevision}
    />
  );
}

render(<Fixture />, document.body);
