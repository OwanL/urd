import type { SessionClient } from "./SessionClient.ts";
import type { SessionIdPage } from "./SessionIdPage.ts";

const pageTimeout = 15_000;

export async function* enumerateSessionPages(
  client: Pick<SessionClient, "list">,
  signal: AbortSignal,
): AsyncGenerator<SessionIdPage> {
  const cursors = new Set<string>();
  let cursor: string | undefined;
  do {
    if (signal.aborted) return;
    const pageSignal = AbortSignal.any([signal, AbortSignal.timeout(pageTimeout)]);
    const page = await client.list(cursor, pageSignal);
    if (signal.aborted) return;
    pageSignal.throwIfAborted();
    if (
      !Array.isArray(page?.sessionIds) ||
      page.sessionIds.some((id) => typeof id !== "string" || !id) ||
      (page.nextCursor !== null &&
        (typeof page.nextCursor !== "string" || !page.nextCursor || cursors.has(page.nextCursor)))
    )
      throw new TypeError("Server returned an invalid chat list page.");
    yield page;
    cursor = page.nextCursor ?? undefined;
    if (cursor !== undefined) cursors.add(cursor);
  } while (cursor !== undefined);
}
