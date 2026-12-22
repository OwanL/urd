import { useLayoutEffect, useRef, useState } from "preact/hooks";
import { Icon } from "../../src/controls/Icon.tsx";
import { EntryBrowser, type LogPosition } from "./EntryBrowser.tsx";
import { ENTRY_COUNT } from "./Trace.ts";

export function WorkInspector({
  position,
  onClose,
}: {
  position: LogPosition;
  onClose: () => void;
}) {
  const [ready, setReady] = useState(false);
  const panel = useRef<HTMLDialogElement>(null);
  const close = useRef<HTMLButtonElement>(null);
  useLayoutEffect(() => {
    const dialog = panel.current!;
    const narrow = matchMedia("(max-width: 60rem)");
    function present() {
      if (dialog.open) dialog.close();
      if (narrow.matches) dialog.showModal();
      else dialog.show();
      close.current?.focus({ preventScroll: true });
    }
    present();
    setReady(true);
    narrow.addEventListener("change", present);
    return () => {
      narrow.removeEventListener("change", present);
      dialog.close();
    };
  }, []);

  return (
    <dialog
      id="work-inspector"
      class="work-inspector"
      ref={panel}
      aria-labelledby="inspector-heading"
      onCancel={(event) => {
        event.preventDefault();
        onClose();
      }}
      onKeyDown={(event) => {
        if (event.key === "Escape") {
          event.preventDefault();
          onClose();
        }
      }}
    >
      <header class="inspector-bar">
        <div>
          <h2 id="inspector-heading">Work inspector</h2>
          <span>{ENTRY_COUNT.toLocaleString("en-US")} entries</span>
        </div>
        <button ref={close} aria-label="Close work inspector" type="button" onClick={onClose}>
          <Icon name="close" />
        </button>
      </header>
      {ready && <EntryBrowser searchable position={position} />}
    </dialog>
  );
}
