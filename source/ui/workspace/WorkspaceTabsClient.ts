import { requestJson } from "../http/Requests.ts";
import { RequestError } from "../http/RequestError.ts";
import type { WorkspaceTabChange, WorkspaceTabLayout } from "./WorkspaceTabs.ts";

export class WorkspaceTabsClient {
  private readonly url: URL;

  constructor(origin: URL) {
    this.url = new URL("/api/workspace/tabs", origin);
  }

  async read(signal: AbortSignal): Promise<WorkspaceTabLayout> {
    const deadline = AbortSignal.any([signal, AbortSignal.timeout(15_000)]);
    return parseLayout(await requestJson(this.url, "GET", undefined, deadline));
  }

  async change(revision: number, change: WorkspaceTabChange) {
    try {
      const layout = parseLayout(await requestJson(this.url, "POST", { revision, ...change }));
      return { layout, conflict: false };
    } catch (cause) {
      if (!(cause instanceof RequestError) || cause.status !== 409) throw cause;
      return { layout: parseLayout(cause.responseBody), conflict: true };
    }
  }
}

const sessionIdPattern = /^[\da-f]{8}(-[\da-f]{4}){3}-[\da-f]{12}$/;

function parseLayout(value: unknown): WorkspaceTabLayout {
  if (typeof value !== "object" || value === null) throw new TypeError("Invalid tab layout.");
  const { revision, tabs, pinnedCount } = value as Partial<WorkspaceTabLayout>;
  if (
    !Array.isArray(tabs) ||
    !tabs.every((id: unknown) => typeof id === "string" && sessionIdPattern.test(id)) ||
    new Set(tabs).size !== tabs.length ||
    typeof revision !== "number" ||
    !Number.isSafeInteger(revision) ||
    revision < 0 ||
    typeof pinnedCount !== "number" ||
    !Number.isSafeInteger(pinnedCount) ||
    pinnedCount < 0 ||
    pinnedCount > tabs.length
  )
    throw new TypeError("Invalid tab layout.");
  return { revision, tabs, pinnedCount };
}
