import { after } from "node:test";
import { ServerProcess } from "./ServerProcess.ts";

let servers: ReturnType<typeof ServerProcess.group> | undefined;

// Register teardown on the root, outside the browser suites' own cleanup hooks.
// Each start still owns a fresh server, port and data root.
export function shareTestServers() {
  if (servers) return servers;
  const group = ServerProcess.group();
  after(() => group.stop());
  servers = group;
  return group;
}

export function startTestServer() {
  return (servers ?? ServerProcess).start();
}
