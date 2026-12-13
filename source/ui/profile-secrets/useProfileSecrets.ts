import { useEffect, useRef, useState } from "preact/hooks";
import { RequestError } from "../http/RequestError.ts";
import type { ProfileSecretsClient, ProfileSecretsStatus } from "./ProfileSecretsClient.ts";

export type ProfileSecretsView =
  | ProfileSecretsStatus
  | { readonly state: "checking" | "retrying" | "remote" | "unsupported" | "error" };

const checking: ProfileSecretsView = { state: "checking" };
const pollInterval = 2000;
const pendingWindow = 60_000;
const repairWindow = 180_000;

function readFailure(error: unknown): ProfileSecretsView {
  if (error instanceof RequestError) {
    if (error.status === 403) return { state: "remote" };
    if (error.status === 404) return { state: "unsupported" };
  }
  return { state: "error" };
}

export function useProfileSecrets(
  client: ProfileSecretsClient | undefined,
  onAvailable: () => void,
) {
  const [view, setView] = useState(checking);
  const available = useRef(onAvailable);
  available.current = onAvailable;
  const actions = useRef<{ retry(): void; watchRepair(): void } | null>(null);

  useEffect(() => {
    setView(checking);
    if (!client) return;
    let current = checking;
    let disposed = false;
    let retrying = false;
    let pendingUntil = 0;
    let repairUntil = 0;
    let abort: AbortController | null = null;
    let timer: ReturnType<typeof setTimeout> | undefined;
    const visible = () => document.visibilityState === "visible";
    const publish = (next: ProfileSecretsView) => {
      const recovered =
        next.state === "available" && current.state !== "available" && current.state !== "checking";
      current = next;
      setView(next);
      if (recovered) available.current();
    };
    const publishStatus = (status: ProfileSecretsStatus) => {
      if (status.pending) pendingUntil ||= performance.now() + pendingWindow;
      else pendingUntil = 0;
      publish(status);
    };
    const deadline = () =>
      repairUntil || ("pending" in current && current.pending ? pendingUntil : 0);
    const schedule = () => {
      if (!visible()) return;
      const until = deadline();
      const remaining = until - performance.now();
      if (remaining <= pollInterval && current.state !== "initializing") return;
      const delay = until ? Math.min(remaining, pollInterval) : pollInterval;
      timer = setTimeout(() => void read(true), Math.ceil(delay));
    };
    const read = async (scheduled = false) => {
      if (disposed || !visible() || retrying || abort) return;
      clearTimeout(timer);
      const until = deadline();
      const remaining = until - performance.now();
      if (until && remaining <= 0) {
        if (current.state === "initializing") publish({ state: "error" });
        if (scheduled) return;
        repairUntil = 0;
      }
      const request = new AbortController();
      abort = request;
      if (remaining > 0)
        timer = setTimeout(() => request.abort(), Math.ceil(Math.min(remaining, 5000)));
      try {
        const status = await client.get(request.signal);
        if (request.signal.aborted) return;
        if (repairUntil && status.state === "initializing" && performance.now() < repairUntil)
          return;
        if (!status.setupCommand) repairUntil = 0;
        publishStatus(status);
      } catch (error) {
        if (abort !== request) return;
        const failure = readFailure(error);
        // Preserve the warning and keep watching through transient read failures.
        if (failure.state === "error" && (repairUntil ? performance.now() < until : remaining > 0))
          return;
        repairUntil = 0;
        publish(failure);
      } finally {
        if (abort === request) {
          clearTimeout(timer);
          abort = null;
          schedule();
        }
      }
    };
    const stopRead = () => {
      clearTimeout(timer);
      abort?.abort();
      abort = null;
    };
    const wake = () => {
      if (visible()) void read();
      else stopRead();
    };
    actions.current = {
      retry() {
        if (retrying) return;
        retrying = true;
        repairUntil = 0;
        stopRead();
        publish({ state: "retrying" });
        void client.retry().then(
          (status) => {
            if (disposed) return;
            retrying = false;
            // Retry returns the old warning while the timed-out attempt is still pending.
            if (status.state === "initializing") pendingUntil = 0;
            publishStatus(status);
            schedule();
          },
          (error: unknown) => {
            if (disposed) return;
            retrying = false;
            publish(readFailure(error));
          },
        );
      },
      watchRepair() {
        repairUntil = performance.now() + repairWindow;
        // No writes here: the admin command restarts the host, which initializes its vault on boot.
        stopRead();
        void read();
      },
    };
    document.addEventListener("visibilitychange", wake);
    window.addEventListener("focus", wake);
    void read();
    return () => {
      disposed = true;
      actions.current = null;
      document.removeEventListener("visibilitychange", wake);
      window.removeEventListener("focus", wake);
      stopRead();
    };
  }, [client]);

  return {
    view,
    retry: () => actions.current?.retry(),
    watchRepair: () => actions.current?.watchRepair(),
  };
}
