import type { RefObject } from "preact";
import { useId, useLayoutEffect, useRef, useState } from "preact/hooks";
import { Icon } from "../controls/Icon.tsx";
import { IconButton } from "../controls/IconButton.tsx";
import { Popover } from "../controls/Popover.tsx";
import {
  affectedSessionLabel,
  probeLabel,
  providerFailureLabel,
  type ProviderHealth,
} from "./ProviderHealth.ts";
import "./provider-health.css";

const label = "Provider health";

export function ProviderHealthWarning({
  health,
  focusFallback,
}: {
  health: readonly ProviderHealth[];
  focusFallback: RefObject<HTMLButtonElement | null>;
}) {
  const [open, setOpen] = useState(false);
  const anchor = useRef<HTMLButtonElement>(null);
  const id = useId();
  useLayoutEffect(() => {
    const button = anchor.current;
    const fallback = focusFallback.current;
    return () => {
      const focused = document.activeElement;
      if (focused === button || document.getElementById(id)?.contains(focused))
        fallback?.focus({ preventScroll: true });
    };
  }, [focusFallback, id]);

  return (
    <>
      <IconButton
        buttonRef={anchor}
        class="provider-health-warning"
        icon="warning"
        label={label}
        hint="Provider outage"
        placement="below"
        aria-haspopup="dialog"
        aria-expanded={open}
        aria-controls={open ? id : undefined}
        onClick={() => setOpen((current) => !current)}
      />
      {open && (
        <Popover
          id={id}
          anchor={anchor}
          label={label}
          class="provider-health-popover"
          onClose={() => setOpen(false)}
        >
          <div class="provider-health-title">
            <Icon name="warning" /> {label}
          </div>
          <ul class="provider-health-list">
            {health
              .filter(({ state }) => state === "down")
              .map((provider) => (
                <ProviderOutage key={provider.id} provider={provider} />
              ))}
            {health
              .filter(({ state }) => state !== "down")
              .map((provider) => (
                <li key={provider.id} class="provider-health-available">
                  {provider.name}:{" "}
                  {provider.state === "healthy" ? "no outage detected" : "recovering"}
                </li>
              ))}
          </ul>
        </Popover>
      )}
    </>
  );
}

function ProviderOutage({ provider }: { provider: ProviderHealth }) {
  return (
    <li>
      <strong>{provider.name}</strong>: {providerFailureLabel(provider)}
      {provider.httpStatus && ` (${provider.httpStatus})`}
      {provider.downSince && (
        <>
          {" "}
          · down since{" "}
          <time dateTime={provider.downSince}>
            {new Date(provider.downSince).toLocaleTimeString([], {
              hour: "2-digit",
              minute: "2-digit",
            })}
          </time>
        </>
      )}
      {` · ${probeLabel(provider, Date.now())}`}
      <div class="provider-health-affected">Affected sessions</div>
      {provider.affectedSessions.length ? (
        <ul class="provider-health-sessions">
          {provider.affectedSessions.map((session) => (
            <li key={session.id}>{affectedSessionLabel(session)}</li>
          ))}
        </ul>
      ) : provider.waitingCount ? (
        "No attributed sessions"
      ) : (
        "None waiting"
      )}
    </li>
  );
}
