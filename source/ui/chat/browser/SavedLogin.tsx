import { useEffect, useLayoutEffect, useRef, useState } from "preact/hooks";
import { requestJson } from "../../http/Requests.ts";
import { BrowserIconButton } from "./BrowserIconButton.tsx";
import { browserPagesUrl } from "./BrowserPage.ts";

type LoginAction = "fill" | "save" | "forget";
type LoginStatus =
  | "saved"
  | "filled"
  | "forgotten"
  | "not-saved"
  | "no-form"
  | "empty-form"
  | "site-changed"
  | "unavailable";

const messages: Record<LoginStatus, string> = {
  saved: "Login saved.",
  filled: "Login filled.",
  forgotten: "Login forgotten.",
  "not-saved": "No saved login for this site.",
  "no-form": "No login form found.",
  "empty-form": "Login form is empty.",
  "site-changed": "Site changed. Try again.",
  unavailable: "Saved login unavailable.",
};

export function SavedLogin({
  sessionId,
  pageId,
  origin,
}: {
  sessionId: string;
  pageId: string;
  origin: string;
}) {
  const [open, setOpen] = useState(false);
  const [pending, setPending] = useState(false);
  const [notice, setNotice] = useState<string | null>(null);
  const root = useRef<HTMLDivElement>(null);
  const alive = useRef(true);
  useLayoutEffect(
    () => () => {
      alive.current = false;
    },
    [],
  );
  useEffect(() => {
    if (!open) return;
    const dismiss = (event: PointerEvent) => {
      if (!root.current?.contains(event.target as Node)) setOpen(false);
    };
    document.addEventListener("pointerdown", dismiss);
    return () => document.removeEventListener("pointerdown", dismiss);
  }, [open]);

  const act = async (action: LoginAction) => {
    setOpen(false);
    root.current?.querySelector<HTMLButtonElement>("button")?.focus();
    setPending(true);
    setNotice(
      `${action === "fill" ? "Filling" : action === "save" ? "Saving" : "Forgetting"} login…`,
    );
    try {
      const result = await requestJson<{ status: LoginStatus }>(
        browserPagesUrl(sessionId, `/${encodeURIComponent(pageId)}/login`),
        "POST",
        { action, origin },
      );
      if (alive.current) setNotice(messages[result.status] ?? "Saved login unavailable.");
    } catch {
      if (alive.current) setNotice("Saved login request failed.");
    } finally {
      if (alive.current) setPending(false);
    }
  };

  return (
    <div
      ref={root}
      class="browser-saved-login"
      onFocusOut={(event) => {
        if (!event.currentTarget.contains(event.relatedTarget as Node | null)) setOpen(false);
      }}
      onKeyDown={(event) => {
        if (event.key === "Escape" && open) {
          event.stopPropagation();
          setOpen(false);
          root.current?.querySelector<HTMLButtonElement>("button")?.focus();
        }
      }}
    >
      <BrowserIconButton
        icon="key"
        label="Saved login"
        aria-expanded={open}
        onClick={() => setOpen(!open)}
      />
      {open && (
        <div class="browser-saved-login-menu" aria-label="Saved login actions">
          {(["fill", "save", "forget"] as const).map((action) => (
            <button type="button" disabled={pending} onClick={() => void act(action)}>
              {action === "fill" ? "Fill login" : action === "save" ? "Save login" : "Forget login"}
            </button>
          ))}
        </div>
      )}
      {notice && (
        <div class="browser-saved-login-notice" role="status">
          {notice}
        </div>
      )}
    </div>
  );
}
