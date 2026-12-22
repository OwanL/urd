import { useId, useRef, useState } from "preact/hooks";
import { Popover } from "../../controls/Popover.tsx";
import { Tooltip } from "../../controls/Tooltip.tsx";
import type { BrowserAudioState } from "./BrowserAudio.ts";

export interface BrowserAudioControlModel extends BrowserAudioState {
  toggle(): void;
  setVolume(volume: number): void;
}

function statusText({ status, error }: BrowserAudioState): string {
  switch (status) {
    case "off":
      return "Browser audio is off.";
    case "starting":
      return "Connecting browser audio.";
    case "playing":
      return "Browser audio is on.";
    case "waiting":
      return "Waiting for the browser connection.";
    case "error":
      return error ?? "Browser audio failed.";
  }
}

function Speaker({ muted }: { muted: boolean }) {
  return (
    <svg
      class="browser-audio-speaker"
      viewBox="0 0 24 24"
      fill="none"
      stroke="currentColor"
      stroke-width="1.8"
      stroke-linecap="round"
      stroke-linejoin="round"
      aria-hidden="true"
      focusable="false"
    >
      <path d="M4 9v6h4l5 4V5L8 9H4Z" />
      {muted ? (
        <path d="m17 9 4 6m0-6-4 6" />
      ) : (
        <path d="M16 9a5 5 0 0 1 0 6m2.5-9a9 9 0 0 1 0 12" />
      )}
    </svg>
  );
}

export function BrowserAudioControl({ control }: { control: BrowserAudioControlModel }) {
  const [volumeOpen, setVolumeOpen] = useState(false);
  const volumeButton = useRef<HTMLButtonElement>(null);
  const slider = useRef<HTMLInputElement>(null);
  const statusId = useId();
  const status = statusText(control);
  const pending = control.status === "starting" || control.status === "waiting";

  return (
    <div class="browser-audio-controls">
      <Tooltip content={status}>
        <button
          type="button"
          class="browser-audio-toggle"
          data-status={control.status}
          aria-label={control.enabled ? "Mute browser audio" : "Enable browser audio"}
          aria-pressed={control.enabled}
          aria-busy={pending}
          aria-describedby={statusId}
          onClick={control.toggle}
        >
          <Speaker muted={!control.enabled} />
        </button>
      </Tooltip>
      <button
        ref={volumeButton}
        type="button"
        class="browser-audio-volume-trigger"
        aria-label="Browser audio volume"
        aria-expanded={volumeOpen}
        onClick={() => setVolumeOpen((open) => !open)}
      >
        <svg viewBox="0 0 24 24" aria-hidden="true" focusable="false">
          <path d="m7 10 5 5 5-5" />
        </svg>
      </button>
      <span id={statusId} class="browser-audio-status-accessible" role="status" aria-live="polite">
        {status}
      </span>
      {(pending || control.status === "error") && (
        <span
          class={`browser-audio-state${control.status === "error" ? " is-error" : ""}`}
          aria-hidden="true"
          title={status}
        >
          {pending ? (control.status === "starting" ? "Connecting…" : "Waiting…") : "Audio failed"}
        </span>
      )}
      {volumeOpen && (
        <Popover
          anchor={volumeButton}
          focusAnchor={volumeButton}
          initialFocus={slider}
          class="browser-audio-popover"
          role="dialog"
          label="Browser audio volume"
          placement="below"
          onClose={(returnFocus) => {
            setVolumeOpen(false);
            if (returnFocus) volumeButton.current?.focus({ preventScroll: true });
          }}
        >
          <label class="browser-audio-slider-label">
            <span>Volume</span>
            <output>{Math.round(control.volume * 100)}%</output>
            <input
              ref={slider}
              type="range"
              min="0"
              max="100"
              step="1"
              value={Math.round(control.volume * 100)}
              aria-label="Browser audio volume"
              aria-valuetext={`${Math.round(control.volume * 100)}%`}
              onInput={(event) => control.setVolume(event.currentTarget.valueAsNumber / 100)}
            />
          </label>
        </Popover>
      )}
    </div>
  );
}
