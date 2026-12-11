import { useEffect, useRef, useState } from "preact/hooks";
import { RequestError } from "../http/RequestError.ts";
import type {
  ProfileSecretsClient,
  ProfileSecretsStatus as Status,
} from "./ProfileSecretsClient.ts";

type View = Status | { readonly state: "checking" | "retrying" | "remote" | "error" };

export function ProfileSecretsStatus({
  client,
  onAvailable,
}: {
  client: ProfileSecretsClient;
  onAvailable: () => void;
}) {
  const [view, setView] = useState<View>({ state: "checking" });
  const [retry, setRetry] = useState(0);
  const available = useRef(onAvailable);
  available.current = onAvailable;
  const previous = useRef<View["state"]>("checking");
  const retryPending = useRef(false);

  useEffect(() => {
    let disposed = false;
    let abort: AbortController | null = null;
    let timer: ReturnType<typeof setTimeout> | undefined;
    const publish = (next: View) => {
      if (disposed) return;
      const was = previous.current;
      previous.current = next.state;
      setView(next);
      if (next.state === "available" && was !== "available" && was !== "checking")
        available.current();
    };
    const fail = (error: unknown) => {
      publish({
        state:
          error instanceof RequestError && (error.status === 403 || error.status === 404)
            ? "remote"
            : "error",
      });
    };
    const read = async () => {
      if (disposed || document.visibilityState !== "visible" || retryPending.current) return;
      abort = new AbortController();
      const current = abort;
      try {
        const status = await client.get(current.signal);
        if (current.signal.aborted || disposed) return;
        publish(status);
        if (status.state === "initializing") timer = setTimeout(() => void read(), 2000);
      } catch (error) {
        if (!current.signal.aborted && !disposed) fail(error);
      } finally {
        if (abort === current) abort = null;
      }
    };
    const visibility = () => {
      clearTimeout(timer);
      abort?.abort();
      abort = null;
      if (document.visibilityState === "visible") void read();
    };
    document.addEventListener("visibilitychange", visibility);
    if (retry > 0) {
      retryPending.current = true;
      publish({ state: "retrying" });
      void client.retry().then(
        (status) => {
          retryPending.current = false;
          if (disposed) return;
          publish(status);
          if (status.state === "initializing" && document.visibilityState === "visible")
            timer = setTimeout(() => void read(), 2000);
        },
        (error: unknown) => {
          retryPending.current = false;
          if (!disposed) fail(error);
        },
      );
    } else void read();
    return () => {
      disposed = true;
      document.removeEventListener("visibilitychange", visibility);
      clearTimeout(timer);
      abort?.abort();
    };
  }, [client, retry]);

  if (view.state === "available") return null;
  const pending =
    view.state === "checking" || view.state === "retrying" || view.state === "initializing";
  return (
    <div class="provider-settings-warning" role="status">
      <p>
        {view.state === "remote"
          ? "Manage credential storage on the Urd host. Unlock the OS vault locally."
          : pending
            ? view.state === "retrying"
              ? "Retrying credential storage…"
              : "Checking credential storage…"
            : view.state === "invalidData"
              ? "Saved credential data could not be read. Check the profile and its original vault key before retrying."
              : view.state === "keyUnavailable"
                ? "The original profile key is unavailable. Unlock the original OS vault and retry."
                : "Credential storage is unavailable. Unlock the OS vault and retry in Settings."}
      </p>
      {!pending && view.state !== "remote" && (
        <div>
          <button type="button" onClick={() => setRetry((value) => value + 1)}>
            Retry
          </button>
        </div>
      )}
    </div>
  );
}
