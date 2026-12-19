import { render } from "preact";
import "../../base.css";
import "../../settings/settings.css";
import { PreferencesClient } from "../../preferences/PreferencesClient.ts";
import { usePreferences } from "../../preferences/usePreferences.ts";
import { ModelPreferencesSettings } from "../../settings/ModelPreferencesSettings.tsx";
import { ProviderClient } from "../../providers/ProviderClient.ts";

const preferencesClient = new PreferencesClient(new URL(window.location.href));
const providerClient = new ProviderClient(new URL(window.location.href));

function Fixture() {
  const state = usePreferences(preferencesClient);
  return <ModelPreferencesSettings client={providerClient} state={state} view="purposes" active />;
}

render(<Fixture />, document.body);
