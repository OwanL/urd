import { useCallback, useLayoutEffect, useRef } from "preact/hooks";

// Only transfer focus if it remains on the breadcrumb while the next transcript loads.
export function useBreadcrumbFocus(
  selected: string | null,
  visible: string | null,
  reveal: (session: string) => void,
) {
  type Handoff = { session: string; source: Element };
  const pending = useRef<Handoff | null>(null);
  const transfer = useRef<Handoff | null>(null);

  useLayoutEffect(() => {
    if (pending.current?.session !== selected) pending.current = null;
    const ready = transfer.current;
    if (!ready) return;
    if (ready.session !== selected || ready.session === visible) transfer.current = null;
    if (ready.session !== selected || ready.session !== visible) return;
    const active = document.activeElement;
    if (active !== ready.source && (active !== document.body || ready.source.isConnected)) return;
    document
      .querySelector<HTMLElement>("#chat-view [data-transcript]")
      ?.focus({ preventScroll: true });
  }, [selected, visible]);

  const navigate = useCallback((session: string | null) => {
    const source = document.activeElement;
    pending.current =
      session && source?.closest(".subagent-breadcrumb") ? { session, source } : null;
    transfer.current = null;
  }, []);
  const revealWithFocus = useCallback(
    (session: string) => {
      if (pending.current?.session === session) {
        if (document.activeElement === pending.current.source) transfer.current = pending.current;
        pending.current = null;
      }
      reveal(session);
    },
    [reveal],
  );
  return { navigate, reveal: revealWithFocus };
}
