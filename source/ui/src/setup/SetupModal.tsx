import type { ComponentChildren } from "preact";
import { useEffect, useId, useLayoutEffect, useRef } from "preact/hooks";
import "./setup.css";

export const setupTitles = {
  directory: "Default working directory",
  provider: "Set up a provider",
  models: "Assign models",
  sources: "Sources",
};

// Setup cannot be dismissed; it closes by unmounting once the server confirms completion.
export function SetupModal({ title, children }: { title: string; children: ComponentChildren }) {
  const dialog = useRef<HTMLDialogElement>(null);
  const heading = useRef<HTMLHeadingElement>(null);
  const shownTitle = useRef(title);
  const titleId = useId();
  useEffect(() => {
    // Window listeners run after nested popovers handle Escape, then stop the dialog close request.
    const keepOpen = (event: KeyboardEvent) => {
      if (event.key === "Escape") event.preventDefault();
    };
    window.addEventListener("keydown", keepOpen);
    return () => window.removeEventListener("keydown", keepOpen);
  }, []);
  useLayoutEffect(() => {
    const opening = !dialog.current?.open;
    if (opening) dialog.current?.showModal();
    if (shownTitle.current === title && !(opening && title === setupTitles.provider)) return;
    shownTitle.current = title;
    const providerHeading =
      title === setupTitles.provider
        ? (dialog.current?.querySelector<HTMLElement>(".provider-settings-panel-heading h3") ??
          dialog.current?.querySelector<HTMLElement>(".provider-settings"))
        : null;
    (providerHeading ?? heading.current)?.focus();
  });
  const providerStep = title === setupTitles.provider;
  return (
    <dialog
      ref={dialog}
      class="setup-dialog"
      aria-label={providerStep ? title : undefined}
      aria-labelledby={providerStep ? undefined : titleId}
      onCancel={(event) => event.preventDefault()}
      onClose={() => dialog.current?.showModal()}
    >
      {!providerStep && (
        <header class="setup-header">
          <h2 id={titleId} ref={heading} tabIndex={-1}>
            {title}
          </h2>
        </header>
      )}
      {children}
    </dialog>
  );
}
