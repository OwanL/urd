import { useLayoutEffect, useState } from "preact/hooks";

type Read<T> = (signal: AbortSignal) => Promise<T>;
type Result<T> = { read: Read<T> } & (
  | { failed: false; value: T }
  | { failed: true; error: unknown }
);

// The memoized reader is the request key. Pause to keep a successful result
// across collapse, or pass null to discard it entirely.
export function useLatestRead<T>(read: Read<T> | null, active = true) {
  const [result, setResult] = useState<Result<T> | null>(null);
  const current = result?.read === read ? result : null;
  useLayoutEffect(() => {
    if (!read || !active) {
      if (!current || current.failed) setResult(null);
      return;
    }
    if (current) return;
    const controller = new AbortController();
    const { signal } = controller;
    async function load(request: Read<T>) {
      try {
        const value = await request(signal);
        if (!signal.aborted) setResult({ read: request, failed: false, value });
      } catch (error) {
        if (!signal.aborted) setResult({ read: request, failed: true, error });
      }
    }
    void load(read);
    return () => controller.abort();
  }, [read, active, current]);

  return {
    value: current && !current.failed ? current.value : undefined,
    failed: current?.failed === true,
    error: current?.failed ? current.error : undefined,
    retry: () => setResult(null),
  };
}
