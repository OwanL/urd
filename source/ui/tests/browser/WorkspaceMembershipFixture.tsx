import { render } from "preact";
import "../../base.css";
import { ProviderClient } from "../../providers/ProviderClient.ts";
import { Workspace } from "../../workspace/Workspace.tsx";

render(<Workspace providerClient={new ProviderClient(new URL(location.href))} />, document.body);
