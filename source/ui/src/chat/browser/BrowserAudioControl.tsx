import { useId, useRef, useState } from "preact/hooks";
import type { IconName } from "../../controls/Icon.tsx";
import { IconButton } from "../../controls/IconButton.tsx";
import { Popover } from "../../controls/Popover.tsx";
import type { BrowserAudioState } from "./BrowserAudio.ts";

export interface BrowserAudioControlModel extends BrowserAudioState {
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
  const [open, setOpen] = useState(false);
  const button = useRef<HTMLButtonElement>(null);
  const slider = useRef<HTMLInputElement>(null);
  const statusId = useId();
  const { icon, status } = speaker(control);
  const pending = control.status === "starting" || control.status === "waiting";
  const percent = Math.round(control.volume * 100);

  return (
    <div class="browser-audio-controls" data-status={control.status}>
      <IconButton
        buttonRef={button}
        icon={icon}
        label={volumeLabel}
        hint={pending || control.status === "error" ? status : undefined}
        aria-busy={pending}
        aria-expanded={open}
        aria-haspopup="dialog"
        aria-describedby={statusId}
        onClick={() => setOpen(!open)}
      />
      <span id={statusId} class="browser-audio-status-accessible" role="status">
        {status}
      </span>
      {open && (
        <Popover
          anchor={button}
          initialFocus={slider}
          class="browser-audio-popover"
          label={volumeLabel}
          onClose={() => setOpen(false)}
        >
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
            aria-orientation="vertical"
            aria-valuetext={`${percent}%`}
            onInput={(event) => control.setVolume(event.currentTarget.valueAsNumber / 100)}
          />
        </Popover>
      )}
    </div>
  );
}
