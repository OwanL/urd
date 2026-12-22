import { createContext, type ComponentChildren } from "preact";
import { useContext, useEffect, useRef, useState } from "preact/hooks";
import { Icon } from "../../controls/Icon.tsx";
import { Popover } from "../../controls/Popover.tsx";
import "./browser-link.css";

export type BrowserLinkSource = "message" | "question";
export interface BrowserLinkRequest {
  pageId: string;
  source: BrowserLinkSource;
  button: HTMLButtonElement;
  finish(notice?: string): void;
}
export const OpenBrowserPage = createContext<((request: BrowserLinkRequest) => void) | null>(null);

export function browserPageId(destination: string | undefined) {
  return /^urd:browser\/([\da-f]{8}-[\da-f]{4}-[\da-f]{4}-[\da-f]{4}-[\da-f]{12})$/iu
    .exec(destination ?? "")?.[1]
    ?.toLowerCase();
}

export function BrowserLink({
  pageId,
  source,
  children,
}: {
  pageId: string;
  source: BrowserLinkSource;
  children: ComponentChildren;
}) {
  const open = useContext(OpenBrowserPage);
  const anchor = useRef<HTMLButtonElement>(null);
  const [pending, setPending] = useState(false);
  const [notice, setNotice] = useState<string>();
  useEffect(() => {
    if (!notice) return;
    const timeout = window.setTimeout(() => setNotice(undefined), 4000);
    return () => clearTimeout(timeout);
  }, [notice]);

  function activate() {
    if (!open || !anchor.current || pending) return;
    setNotice(undefined);
    setPending(true);
    open({
      pageId,
      source,
      button: anchor.current,
      finish(message) {
        setPending(false);
        setNotice(message);
      },
    });
  }

  if (!open) return <>{children}</>;
  return (
    <span class="browser-link-anchor">
      <button
        class="browser-link"
        type="button"
        ref={anchor}
        aria-busy={pending}
        onClick={activate}
      >
        <Icon name="browser" />
        <span>{children}</span>
      </button>
      {notice && (
        <Popover
          anchor={anchor}
          role="tooltip"
          autoFocus={false}
          onClose={() => setNotice(undefined)}
        >
          <span role="status">{notice}</span>
        </Popover>
      )}
    </span>
  );
}
