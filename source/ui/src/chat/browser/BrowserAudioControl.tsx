import { useId, useLayoutEffect, useRef, useState } from "preact/hooks";
import type { IconName } from "../../controls/Icon.tsx";
import { IconButton } from "../../controls/IconButton.tsx";
import { Popover } from "../../controls/Popover.tsx";
import type { BrowserAudioState } from "./BrowserAudio.ts";

export interface BrowserAudioControlModel extends BrowserAudioState {
  toggle(): void;
  setVolume(volume: number): void;
}

function speaker({ status, error, volume }: BrowserAudioState): { icon: IconName; status: string } {
  switch (status) {
    case "off":
      return { icon: "volume-muted", status: "Browser audio is off." };
    case "starting":
      return { icon: "volume-pending", status: "Connecting browser audio." };
    case "playing":
      return { icon: volume < 0.5 ? "volume-low" : "volume", status: "Browser audio is on." };
    case "waiting":
      return { icon: "volume-pending", status: "Waiting for the browser connection." };
    case "error":
      return { icon: "volume-error", status: error ?? "Browser audio failed." };
  }
}

const volumeLabel = "Browser audio volume";

export function BrowserAudioControl({ control }: { control: BrowserAudioControlModel }) {
  const [compact, setCompact] = useState(false);
  const [open, setOpen] = useState(false);
  const controls = useRef<HTMLDivElement>(null);
  const button = useRef<HTMLButtonElement>(null);
  const slider = useRef<HTMLInputElement>(null);
  const statusId = useId();
  const { icon, status } = speaker(control);
  const pending = control.status === "starting" || control.status === "waiting";
  const toggleLabel = control.enabled ? "Mute browser audio" : "Enable browser audio";
  const percent = Math.round(control.volume * 100);

  // A docked or floating viewer can be narrow even on a wide desktop.
  useLayoutEffect(() => {
    const header = controls.current?.closest("header");
    if (!header) return;
    const layout = () => {
      const narrow = header.clientWidth < 460;
      if (compact === narrow) return;
      if (controls.current?.contains(document.activeElement))
        button.current?.focus({ preventScroll: true });
      setOpen(false);
      setCompact(narrow);
    };
    const observer = new ResizeObserver(layout);
    observer.observe(header);
    layout();
    return () => observer.disconnect();
  }, [compact]);

  const range = (
    <input
      ref={slider}
      class="browser-audio-slider"
      type="range"
      min="0"
      max="100"
      step="1"
      value={percent}
      style={{ "--volume": `${percent}%` }}
      aria-label={volumeLabel}
      aria-orientation={compact ? "vertical" : "horizontal"}
      aria-valuetext={`${percent}%`}
      onInput={(event) => control.setVolume(event.currentTarget.valueAsNumber / 100)}
    />
  );
  return (
    <div ref={controls} class="browser-audio-controls" data-status={control.status}>
      <IconButton
        buttonRef={button}
        icon={icon}
        label={compact ? volumeLabel : toggleLabel}
        hint={pending || control.status === "error" ? status : undefined}
        aria-pressed={compact ? undefined : control.enabled}
        aria-busy={pending}
        aria-expanded={compact ? open : undefined}
        aria-haspopup={compact ? "dialog" : undefined}
        aria-describedby={statusId}
        onClick={compact ? () => setOpen(!open) : control.toggle}
      />
      <span id={statusId} class="browser-audio-status-accessible" role="status">
        {status}
      </span>
      {!compact && range}
      {compact && open && (
        <Popover
          anchor={button}
          initialFocus={slider}
          class="browser-audio-popover"
          label={volumeLabel}
          onClose={() => setOpen(false)}
        >
          {range}
          <IconButton
            icon={icon}
            label={toggleLabel}
            aria-pressed={control.enabled}
            aria-describedby={statusId}
            onClick={control.toggle}
          />
        </Popover>
      )}
    </div>
  );
}
