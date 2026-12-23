import type { ProviderConnection } from "../../ProviderConnection.ts";
import { providerLabel } from "../../ProviderLabel.ts";

export function providerHostname(endpoint: string): string {
  try {
    return new URL(endpoint).hostname;
  } catch {
    return "";
  }
}

export function matchesConnection(connection: ProviderConnection, search: string): boolean {
  const query = search.trim().toLocaleLowerCase();
  return [providerLabel(connection), connection.name, connection.route, connection.endpoint].some(
    (value) => value.toLocaleLowerCase().includes(query),
  );
}
