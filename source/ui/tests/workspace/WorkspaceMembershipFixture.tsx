import { render } from "preact";
import "../../src/base.css";
import { ProviderClient } from "../../src/providers/ProviderClient.ts";
import { Workspace } from "../../src/workspace/Workspace.tsx";

render(<Workspace providerClient={new ProviderClient(new URL(location.href))} />, document.body);
