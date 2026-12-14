import type { ComponentChildren } from "preact";
import {
  useCallback,
  useEffect,
  useId,
  useLayoutEffect,
  useMemo,
  useRef,
  useState,
} from "preact/hooks";
import { Tooltip } from "../../controls/Tooltip.tsx";
import { BrowserAudio, initialAudioState } from "./BrowserAudio.ts";
import type { BrowserAudioState } from "./BrowserAudio.ts";
import { pageTitle, readBrowserPages, type BrowserPage } from "./BrowserPage.ts";
import { Icon } from "../../controls/Icon.tsx";
import { OpenBrowserPage, type BrowserLinkRequest } from "./BrowserLink.tsx";
import { BrowserPageView } from "./BrowserPageView.tsx";
import { BrowserAudioControl } from "./BrowserAudioControl.tsx";
import type { BrowserAudioControlModel } from "./BrowserAudioControl.tsx";
import { BrowserWindow } from "./BrowserWindow.tsx";
import { SavedLogin } from "./SavedLogin.tsx";
import "./browser-viewer.css";

interface BrowserViewerProps {
  sessionId: string;
  active: boolean;
  visible: boolean;
  refresh: number;
  browserRefresh: number;
  onReturnToQuestion: (() => void) | undefined;
  children(launcher: ComponentChildren): ComponentChildren;
}

export function BrowserViewer({
  sessionId,
  active,
  visible,
  refresh,
  browserRefresh,
  onReturnToQuestion,
  children,
}: BrowserViewerProps) {
  const [pages, setPages] = useState<readonly BrowserPage[]>([]);
  const [savedLoginsAvailable, setSavedLoginsAvailable] = useState(false);
  const [readFailure, setReadFailure] = useState<string | null>(null);
  const [open, setOpen] = useState(false);
  const [fromQuestion, setFromQuestion] = useState(false);
  const [selectedPageId, setSelectedPageId] = useState<string | null>(null);
  const [audioState, setAudioState] = useState<BrowserAudioState>(initialAudioState);
  const dismissedLoginPrompts = useRef(new Set<string>());
  const trigger = useRef<HTMLButtonElement>(null);
  const returnFocus = useRef<(() => void) | null>(null);
  const panelId = useId();
  const hasPages = pages.length > 0;
  const viewerOpen = active && open && hasPages;
  const audioManager = useMemo(
    () => (viewerOpen ? new BrowserAudio(setAudioState) : null),
    [viewerOpen],
  );

  const pendingLink = useRef<BrowserLinkRequest | null>(null);
  const [linkRevision, setLinkRevision] = useState(0);
  const openLink = useCallback((request: BrowserLinkRequest) => {
    pendingLink.current?.finish();
    pendingLink.current = request;
    setLinkRevision((revision) => revision + 1);
  }, []);
  const toggleAudio = useCallback(() => audioManager?.toggle(), [audioManager]);
  const setAudioVolume = useCallback(
    (volume: number) => audioManager?.setVolume(volume),
    [audioManager],
  );

  function finishLink(notice?: string) {
    pendingLink.current?.finish(notice);
    pendingLink.current = null;
  }

  // A link can outlive its tab. Check a fresh list and carry the intent through any
  // intervening page refresh, but never substitute the agent's currently active tab.
  useEffect(() => {
    if (!active) {
      finishLink();
      return;
    }
    const controller = new AbortController();
    const link = pendingLink.current;
    readBrowserPages(sessionId, controller.signal)
      .then((result) => {
        if (controller.signal.aborted) return;
        const nextPages = result.pages ?? [];
        const dismissed = dismissedLoginPrompts.current;
        if (dismissed.size) {
          const livePrompts = new Set(nextPages.map((page) => page.loginPrompt?.id));
          for (const id of dismissed) if (!livePrompts.has(id)) dismissed.delete(id);
        }
        setPages(nextPages);
        setSavedLoginsAvailable(result.savedLogins === true);
        setReadFailure(null);
        if (!nextPages.length) setOpen(false);
        setSelectedPageId((current) => {
          if (nextPages.some((page) => page.id === current)) return current;
          return (nextPages.find((page) => page.active) ?? nextPages[0])?.id ?? null;
        });
        if (!link || link !== pendingLink.current) return;
        if (!link.button.isConnected) return finishLink();
        if (!nextPages.some((page) => page.id === link.pageId))
          return finishLink("This tab is no longer open.");
        setSelectedPageId(link.pageId);
        setFromQuestion(link.source === "question");
        setOpen(true);
        finishLink();
      })
      .catch((failure) => {
        if (controller.signal.aborted) return;
        if (link && link === pendingLink.current)
          return finishLink("Couldn’t check this tab. Try again.");
        setReadFailure(failure instanceof Error ? failure.message : "Browser pages unavailable.");
      });
    return () => controller.abort();
  }, [sessionId, active, refresh, browserRefresh, linkRevision]);

  useLayoutEffect(() => {
    if (open || !returnFocus.current) return;
    returnFocus.current();
    returnFocus.current = null;
  }, [open]);

  useLayoutEffect(() => {
    if (!audioManager) {
      setAudioState(initialAudioState);
      return;
    }
    return () => audioManager.dispose();
  }, [audioManager]);

  const audioControl: BrowserAudioControlModel | null = audioManager
    ? { ...audioState, toggle: toggleAudio, setVolume: setAudioVolume }
    : null;
  const minimize = (focus = () => trigger.current?.focus({ preventScroll: true })) => {
    finishLink();
    returnFocus.current = focus;
    setOpen(false);
  };
  const selected = pages.find((page) => page.id === selectedPageId) ?? pages[0];
  let origin: string | null = null;
  try {
    const url = new URL(selected?.url ?? "");
    if (url.protocol === "https:") origin = url.origin;
  } catch {
    // Pages without a valid HTTPS URL cannot use saved logins.
  }
  const prompt = selected?.loginPrompt;
  let validPrompt = false;
  if (prompt) {
    try {
      const url = new URL(prompt.origin);
      validPrompt =
        url.protocol === "https:" &&
        url.origin === prompt.origin &&
        (prompt.kind === "save" || (prompt.kind === "fill" && prompt.origin === origin));
    } catch {
      // Ignore invalid prompt origins.
    }
  }
  const launcher = active && hasPages && (
    <Tooltip
      content={
        <>
          {open ? "Minimize browser" : "Join browser"}
          {pages.map((page) => (
            <span class="tooltip-detail" key={page.id}>
              {pageTitle(page)}
            </span>
          ))}
        </>
      }
    >
      <button
        ref={trigger}
        type="button"
        class="browser-launcher"
        aria-label={open ? "Minimize browser" : "Join browser"}
        aria-expanded={open}
        aria-controls={open ? panelId : undefined}
        onClick={() => {
          if (open) minimize();
          else {
            finishLink();
            setFromQuestion(false);
            setOpen(true);
          }
        }}
      >
        <svg
          class="browser-launcher-contour"
          viewBox="0 0 47 44"
          aria-hidden="true"
          focusable="false"
        >
          <path d="M0 29.5C4.7 29.5 8.5 25.7 8.5 21V12A6.5 6.5 0 0 1 15 5.5H31A6.5 6.5 0 0 1 37.5 12V22.5C37.5 26.5 38.3 28 41.2 29.5C44.6 31.3 46.5 34 46.5 38.5V44" />
        </svg>
        <Icon name="browser" />
      </button>
    </Tooltip>
  );

  return (
    <>
      <OpenBrowserPage.Provider value={openLink}>
        <div class="chat-pane">{children(launcher)}</div>
      </OpenBrowserPage.Provider>
      <BrowserWindow
        id={panelId}
        open={viewerOpen}
        pages={pages}
        selected={selected}
        audioControl={audioControl ? <BrowserAudioControl control={audioControl} /> : null}
        savedLoginControl={
          viewerOpen && savedLoginsAvailable && selected && (origin || validPrompt) ? (
            <SavedLogin
              key={JSON.stringify([sessionId, selected.id])}
              sessionId={sessionId}
              pageId={selected.id}
              origin={origin}
              prompt={validPrompt ? prompt : null}
              dismissedPrompts={dismissedLoginPrompts.current}
            />
          ) : undefined
        }
        onSelect={(id) => {
          finishLink();
          if (id !== selectedPageId) setSelectedPageId(id);
        }}
        onMinimize={() => minimize()}
        onQuestion={
          fromQuestion && onReturnToQuestion ? () => minimize(onReturnToQuestion) : undefined
        }
      >
        {readFailure && (
          <p class="browser-viewer-notice" role="status">
            {readFailure}
          </p>
        )}
        {selected && audioManager && (
          <BrowserPageView
            key={selected.id}
            sessionId={sessionId}
            page={selected}
            enabled={visible}
            audioController={audioManager}
          />
        )}
      </BrowserWindow>
    </>
  );
}
