import { useLayoutEffect, useRef, useState } from "preact/hooks";
import { IconButton } from "../../../controls/IconButton.tsx";
import { Popover } from "../../../controls/Popover.tsx";
import type { ProviderConnection } from "../../ProviderConnection.ts";
import type { ProviderSettingsState } from "../useProviderSettings.ts";

export function ProviderConnectionMenu({
  state,
  connection,
  disabled,
}: {
  state: ProviderSettingsState;
  connection: ProviderConnection;
  disabled: boolean;
}) {
  const anchor = useRef<HTMLButtonElement>(null);
  const [open, setOpen] = useState(false);
  const confirming = useRef(false);
  const blocked =
    disabled ||
    (connection.authentication !== "none" &&
      state.credentials[connection.id]?.credentialsUnavailable);

  useLayoutEffect(() => {
    if (!confirming.current || state.confirmation) return;
    confirming.current = false;
    anchor.current?.focus();
  }, [state.confirmation]);

  function confirm(kind: "disconnect" | "remove") {
    setOpen(false);
    confirming.current = true;
    state.actions.requestConfirmation(kind, connection);
  }

  return (
    <>
      <IconButton
        icon="more"
        label="Provider actions"
        buttonRef={anchor}
        disabled={blocked}
        aria-haspopup="menu"
        aria-expanded={open}
        onClick={() => setOpen(!open)}
      />
      {open && (
        <Popover
          role="menu"
          label="Provider actions"
          anchor={anchor}
          onClose={() => setOpen(false)}
        >
          <button
            type="button"
            role="menuitem"
            disabled={blocked}
            onClick={() => confirm("disconnect")}
          >
            Disconnect
          </button>
          <button
            type="button"
            role="menuitem"
            class="provider-settings-danger"
            disabled={blocked}
            onClick={() => confirm("remove")}
          >
            Remove provider
          </button>
        </Popover>
      )}
    </>
  );
}
