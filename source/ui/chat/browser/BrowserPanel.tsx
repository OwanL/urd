import type { ComponentChildren } from "preact";
import { useLayoutEffect, useRef } from "preact/hooks";
import { Tooltip } from "../../controls/Tooltip.tsx";
import { IconButton } from "../../controls/IconButton.tsx";
import { pageTitle, type BrowserPage } from "./BrowserPage.ts";

interface BrowserPanelProps {
  id: string;
  open: boolean;
  maximized: boolean;
  pages: readonly BrowserPage[];
  selected: BrowserPage | undefined;
  savedLoginControl: ComponentChildren;
  audioControl: ComponentChildren;
  onSelect(id: string): void;
  onMinimize(): void;
  onToggleMaximize(): void;
  children: ComponentChildren;
}

export function BrowserPanel({
  id,
  open,
  maximized,
  pages,
  selected,
  savedLoginControl,
  audioControl,
  onSelect,
  onMinimize,
  onToggleMaximize,
  children,
}: BrowserPanelProps) {
  const panel = useRef<HTMLElement>(null);
  useLayoutEffect(() => {
    if (!open) return;
    panel.current
      ?.querySelector<HTMLElement>(".browser-page-surface")
      ?.focus({ preventScroll: true });
  }, [open]);
  if (!open) return null;
  const showTabs = pages.length > 1;

  const moveTabFocus = (event: KeyboardEvent) => {
    if (!selected) return;
    const index = pages.indexOf(selected);
    const next =
      event.key === "Home"
        ? 0
        : event.key === "End"
          ? pages.length - 1
          : event.key === "ArrowRight"
            ? (index + 1) % pages.length
            : event.key === "ArrowLeft"
              ? (index + pages.length - 1) % pages.length
              : null;
    if (next === null) return;
    event.preventDefault();
    const page = pages[next]!;
    onSelect(page.id);
    document.getElementById(`${id}-${page.id}`)?.focus();
  };

  return (
    <section
      id={id}
      ref={panel}
      class="browser-viewer-panel"
      data-mode={maximized ? "maximized" : "dock"}
      aria-label="Browser window"
    >
      <header class="browser-viewer-header">
        {showTabs ? (
          <nav
            class="browser-viewer-tabs"
            role="tablist"
            aria-label="Browser pages"
            onKeyDown={moveTabFocus}
          >
            {pages.map((page) => (
              <Tooltip key={page.id} content={page.url}>
                <button
                  type="button"
                  role="tab"
                  id={`${id}-${page.id}`}
                  aria-controls={`${id}-page`}
                  aria-selected={page.id === selected?.id}
                  tabindex={page.id === selected?.id ? 0 : -1}
                  class="browser-viewer-tab"
                  onClick={() => onSelect(page.id)}
                >
                  {pageTitle(page)}
                </button>
              </Tooltip>
            ))}
          </nav>
        ) : (
          <span class="browser-viewer-title" title={selected?.url}>
            {selected ? pageTitle(selected) : "Browser"}
          </span>
        )}
        {savedLoginControl}
        {audioControl}
        <IconButton icon="minimize" label="Minimize viewer" onClick={onMinimize} />
        <IconButton
          icon={maximized ? "restore" : "maximize"}
          label={maximized ? "Restore viewer" : "Maximize viewer"}
          onClick={onToggleMaximize}
        />
      </header>
      <div
        class="browser-viewer-body"
        id={`${id}-page`}
        role={showTabs ? "tabpanel" : undefined}
        aria-labelledby={showTabs && selected ? `${id}-${selected.id}` : undefined}
      >
        {children}
      </div>
    </section>
  );
}
