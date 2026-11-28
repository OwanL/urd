import type { RefObject } from "preact";
import { useRef, useState } from "preact/hooks";
import { Popover } from "../../controls/Popover.tsx";
import { initialSnooze, maximumSnoozeMinutes, minuteMs, returnTime } from "./SnoozeDuration.ts";
import "../../controls/range-input.css";
import "./snooze.css";

const minutesPerDay = 24 * 60;
const units = [
  { label: "Days", minutesPerUnit: minutesPerDay, maximum: maximumSnoozeMinutes / minutesPerDay },
  { label: "Hours", minutesPerUnit: 60, maximum: 23 },
  { label: "Minutes", minutesPerUnit: 1, maximum: 59 },
];

export function SnoozePicker({
  anchor,
  title,
  available,
  snooze,
  onClose,
  onSnoozed,
}: {
  anchor: RefObject<HTMLElement | null>;
  title: string;
  available: boolean;
  snooze: (until: string) => Promise<string | null>;
  onClose: () => void;
  onSnoozed: () => void;
}) {
  const [{ from, minutes: initial }] = useState(() => initialSnooze(new Date()));
  const [minutes, setMinutes] = useState(initial);
  const [pending, setPending] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const submitting = useRef(false);
  const submitButton = useRef<HTMLButtonElement>(null);
  const until = new Date(from + minutes * minuteMs);
  const problem =
    !available && !pending ? "Only idle chats with no pending work can be snoozed." : error;

  async function confirm() {
    if (submitting.current || !minutes || !available) return;
    if (until.getTime() <= Date.now()) {
      setError("Choose a return time in the future.");
      return;
    }
    submitting.current = true;
    setPending(true);
    setError(null);
    const failure = await snooze(until.toISOString());
    submitting.current = false;
    setPending(false);
    if (failure) setError(failure);
    else onSnoozed();
  }

  return (
    <Popover
      anchor={anchor}
      label={`Snooze ${title}`}
      class="snooze-picker"
      initialFocus={submitButton}
      onClose={onClose}
    >
      <div class="snooze-sliders">
        {units.map(({ label, minutesPerUnit, maximum }) => {
          const value = Math.floor(minutes / minutesPerUnit) % (maximum + 1);
          const max =
            minutes === maximumSnoozeMinutes && minutesPerUnit < minutesPerDay ? 0 : maximum;
          return (
            <label class="snooze-unit" key={label}>
              <span>{label}</span>
              <input
                class="range-input"
                type="range"
                min={0}
                max={max}
                step={1}
                value={value}
                disabled={pending || max === 0}
                onInput={(event) => {
                  const delta = (event.currentTarget.valueAsNumber - value) * minutesPerUnit;
                  setMinutes(Math.min(maximumSnoozeMinutes, minutes + delta));
                  setError(null);
                }}
              />
              <span class="snooze-unit-value" aria-hidden="true">
                {value}
              </span>
            </label>
          );
        })}
      </div>
      <div class="snooze-footer">
        <output>
          {minutes ? (
            <>
              Returns <strong>{returnTime(until)}</strong>
            </>
          ) : (
            "Choose a duration"
          )}
        </output>
        <button
          type="button"
          class="snooze-confirm"
          ref={submitButton}
          disabled={!available || !minutes}
          aria-busy={pending}
          onClick={() => void confirm()}
        >
          {pending ? "Snoozing…" : "Snooze"}
        </button>
      </div>
      {problem && (
        <div class="snooze-error" role="alert">
          {problem}
        </div>
      )}
    </Popover>
  );
}
