import { requestJson } from "../http/Requests.ts";

export interface ProfileSecretsStatus {
  readonly state: "initializing" | "available" | "unavailable" | "keyUnavailable" | "invalidData";
  readonly pending?: boolean;
  readonly message: string | null;
  readonly setupCommand?: string | null;
}

export class ProfileSecretsClient {
  private readonly origin: string;

  constructor(origin: URL) {
    this.origin = origin.origin;
  }

  get(signal?: AbortSignal): Promise<ProfileSecretsStatus> {
    return requestJson(new URL("/api/profile-secrets", this.origin), "GET", undefined, signal);
  }

  retry(): Promise<ProfileSecretsStatus> {
    return requestJson(new URL("/api/profile-secrets/retry", this.origin), "POST", {});
  }
}
