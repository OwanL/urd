import type { ProviderRoute } from "./ProviderConnection.ts";

// Ephemeral sign-in status; authorization URLs contain public OAuth parameters, not tokens.
export interface ProviderSignIn {
  readonly id: string;
  readonly connectionId: string;
  readonly status: ProviderSignInStatus;
  readonly authorizationUrl: string | null;
  readonly userCode?: string | null;
  readonly catalogRefreshFailed?: boolean;
  readonly expiresAt: string;
  readonly error: string | null;
}

export function usesDeviceSignIn(
  route: string,
): route is Extract<ProviderRoute, "gitHubCopilot" | "openCodeGo"> {
  return route === "gitHubCopilot" || route === "openCodeGo";
}

export type ProviderSignInStatus =
  | "pending"
  | "completing"
  | "completed"
  | "cancelled"
  | "expired"
  | "failed";
