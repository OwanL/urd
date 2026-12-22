import { useEffect, useLayoutEffect, useRef, useState } from "preact/hooks";
import { requestJson } from "../../http/Requests.ts";
import { IconButton } from "../../controls/IconButton.tsx";
import type { BrowserIconName } from "./BrowserIconName.ts";
import { browserPagesUrl, type BrowserPage } from "./BrowserPage.ts";

type LoginAction = "fill" | "save" | "forget" | "save-prompt" | "dismiss-prompt";
type LoginStatus =
  | "saved"
  | "filled"
  | "forgotten"
  | "not-saved"
  | "no-form"
  | "empty-form"
  | "site-changed"
  | "prompt-expired"
  | "dismissed"
  | "unavailable";

const savedLoginIcon: BrowserIconName = "key";

const messages: Record<LoginStatus, string> = {
  saved: "Login saved.",
  filled: "Login filled.",
  forgotten: "Login forgotten.",
  "not-saved": "No saved login for this site.",
  "no-form": "No login form found.",
  "empty-form": "Login form is empty.",
  "site-changed": "Site changed. Try again.",
  "prompt-expired": "Login prompt expired.",
  dismissed: "Login prompt dismissed.",
  unavailable: "Saved login unavailable.",
};

export function SavedLogin({
  sessionId,
  pageId,
  origin,
  prompt,
  dismissedPrompts,
}: {
  sessionId: string;
  pageId: string;
  origin: string | null;
  prompt: BrowserPage["loginPrompt"];
  dismissedPrompts: Set<string>;
}) {
  const [open, setOpen] = useState(false);
  const [pending, setPending] = useState(false);
  const [notice, setNotice] = useState<string | null>(null);
  const [, setPromptVersion] = useState(0);
  const root = useRef<HTMLDivElement>(null);
  const alive = useRef(true);
  const promptKey = prompt?.id;
  const visiblePrompt = prompt && promptKey && !dismissedPrompts.has(promptKey) ? prompt : null;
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

  const act = async (action: LoginAction, actionOrigin: string, promptId?: string) => {
    setOpen(false);
    if (promptId && promptKey) {
      dismissedPrompts.add(promptKey);
      setPromptVersion((version) => version + 1);
    }
    setPending(true);
    setNotice(
      action === "dismiss-prompt"
        ? null
        : `${action === "fill" ? "Filling" : action === "forget" ? "Forgetting" : "Saving"} login…`,
    );
    try {
      const result = await requestJson<{ status: LoginStatus }>(
        browserPagesUrl(sessionId, `/${encodeURIComponent(pageId)}/login`),
        "POST",
        {
          action,
          origin: actionOrigin,
          ...(promptId && action !== "fill" ? { promptId } : {}),
        },
      );
      if (alive.current && (action !== "dismiss-prompt" || result.status !== "dismissed"))
        setNotice(messages[result.status] ?? "Saved login unavailable.");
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
        if (event.key !== "Escape") return;
        if (open) {
          event.stopPropagation();
          setOpen(false);
          root.current?.querySelector<HTMLButtonElement>("button")?.focus();
        } else if (visiblePrompt) {
          event.stopPropagation();
          void act("dismiss-prompt", visiblePrompt.origin, visiblePrompt.id);
        }
      }}
    >
      <IconButton
        icon={savedLoginIcon}
        label="Saved login"
        disabled={!origin}
        aria-expanded={open}
        onClick={() => setOpen(!open)}
      />
      {open && origin && (
        <div class="browser-saved-login-menu" aria-label="Saved login actions">
          {(["fill", "save", "forget"] as const).map((action) => (
            <button
              key={action}
              type="button"
              disabled={pending}
              onClick={() => {
                root.current?.querySelector<HTMLButtonElement>("button")?.focus();
                void act(action, origin);
              }}
            >
              {action === "fill" ? "Fill login" : action === "save" ? "Save login" : "Forget login"}
            </button>
          ))}
        </div>
      )}
      {visiblePrompt && !open && (
        <div
          class="browser-saved-login-prompt"
          role="group"
          aria-label={visiblePrompt.kind === "save" ? "Save login?" : "Use saved login?"}
        >
          <strong>{visiblePrompt.kind === "save" ? "Save login?" : "Use saved login?"}</strong>
          <span class="browser-saved-login-origin">{visiblePrompt.origin}</span>
          <div class="browser-saved-login-actions">
            <button
              type="button"
              disabled={pending}
              onClick={() =>
                void act(
                  visiblePrompt.kind === "save" ? "save-prompt" : "fill",
                  visiblePrompt.origin,
                  visiblePrompt.id,
                )
              }
            >
              {visiblePrompt.kind === "save" ? "Save" : "Fill"}
            </button>
            <button
              type="button"
              onClick={() => void act("dismiss-prompt", visiblePrompt.origin, visiblePrompt.id)}
            >
              {visiblePrompt.kind === "save" ? "Not now" : "Dismiss"}
            </button>
          </div>
        </div>
      )}
      {notice && !visiblePrompt && !open && (
        <div class="browser-saved-login-notice" role="status">
          {notice}
        </div>
      )}
    </div>
  );
}
