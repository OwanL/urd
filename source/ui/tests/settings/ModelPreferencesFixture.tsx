import { render } from "preact";
import "../../src/base.css";
import "../../src/settings/settings.css";
import { PreferencesClient } from "../../src/preferences/PreferencesClient.ts";
import { usePreferences } from "../../src/preferences/usePreferences.ts";
import { ModelPreferencesSettings } from "../../src/settings/ModelPreferencesSettings.tsx";
import { ProviderClient } from "../../src/providers/ProviderClient.ts";

const preferencesClient = new PreferencesClient(new URL(window.location.href));
const providerClient = new ProviderClient(new URL(window.location.href));

function Fixture() {
  const state = usePreferences(preferencesClient);
  return <ModelPreferencesSettings client={providerClient} state={state} view="purposes" active />;
}

render(<Fixture />, document.body);
