import { useEffect, useRef, useState } from "preact/hooks";
import { RequestError } from "../http/RequestError.ts";
import type { ProfileSecretsClient, ProfileSecretsStatus } from "./ProfileSecretsClient.ts";

export type ProfileSecretsView =
  | ProfileSecretsStatus
  | { readonly state: "checking" | "retrying" | "remote" | "unsupported" | "error" };

const checking: ProfileSecretsView = { state: "checking" };
const pollInterval = 2000;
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
    let watchUntil = 0;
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
    const schedule = () => {
      const remaining = watchUntil - performance.now();
      if (
        visible() &&
        (remaining > pollInterval || (!watchUntil && current.state === "initializing"))
      )
        timer = setTimeout(() => {
          if (!watchUntil || performance.now() < watchUntil) void read();
        }, pollInterval);
    };
    const read = async () => {
      clearTimeout(timer);
      if (disposed || !visible() || retrying || abort) return;
      const remaining = watchUntil - performance.now();
      if (remaining <= 0) watchUntil = 0;
      const request = new AbortController();
      abort = request;
      const signal = watchUntil
        ? AbortSignal.any([
            request.signal,
            AbortSignal.timeout(Math.max(1, Math.ceil(Math.min(remaining, 5000)))),
          ])
        : request.signal;
      try {
        const status = await client.get(signal);
        if (request.signal.aborted || disposed) return;
        if (watchUntil && status.state === "initializing" && performance.now() < watchUntil) return;
        if (!status.setupCommand) watchUntil = 0;
        publish(status);
      } catch (error) {
        if (request.signal.aborted || disposed) return;
        const failure = readFailure(error);
        // Keep the copy action and feedback visible while the host restarts.
        if (failure.state === "error" && performance.now() < watchUntil) return;
        watchUntil = 0;
        publish(failure);
      } finally {
        if (abort === request) {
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
        watchUntil = 0;
        stopRead();
        publish({ state: "retrying" });
        void client.retry().then(
          (status) => {
            if (disposed) return;
            retrying = false;
            publish(status);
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
        watchUntil = performance.now() + repairWindow;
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
