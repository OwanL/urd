import { useId, useLayoutEffect, useRef, useState } from "preact/hooks";
import "./settings-slider.css";

interface SettingsSliderProps {
  label: string;
  min: number;
  max: number;
  step: number;
  position: number;
  valueText: string;
  describePosition(position: number): string;
  description?: string;
  disabled: boolean;
  error: string | null;
  commit(position: number): void;
}

export function SettingsSlider({
  label,
  min,
  max,
  step,
  position,
  valueText,
  describePosition,
  description,
  disabled,
  error,
  commit,
}: SettingsSliderProps) {
  const id = useId();
  const slider = useRef<HTMLInputElement>(null);
  const [preview, setPreview] = useState<number | null>(null);
  // Keep the value reviewed at the start of a drag, even if another client saves mid-drag.
  const dragCommit = useRef<typeof commit | null>(null);
  useLayoutEffect(() => {
    const input = slider.current;
    if (!input) return;
    const finish = () => {
      (dragCommit.current ?? commit)(input.valueAsNumber);
      dragCommit.current = null;
      setPreview(null);
    };
    // Preact compatibility maps JSX onChange to input; use the native commit event.
    input.addEventListener("change", finish);
    return () => input.removeEventListener("change", finish);
  }, [commit]);
  const shown = preview === null ? valueText : describePosition(preview);
  return (
    <div class="settings-slider">
      <label htmlFor={id}>{label}</label>
      <input
        ref={slider}
        id={id}
        type="range"
        min={min}
        max={max}
        step={step}
        value={preview ?? position}
        title={description}
        aria-description={description}
        aria-valuetext={shown}
        aria-describedby={error ? `${id}-error` : undefined}
        disabled={disabled}
        onInput={(event) => {
          dragCommit.current ??= commit;
          setPreview(event.currentTarget.valueAsNumber);
        }}
        onBlur={() => {
          dragCommit.current = null;
          setPreview(null);
        }}
      />
      <span class="settings-slider-value" aria-hidden="true">
        {shown}
      </span>
      {error && (
        <div class="general-settings-feedback">
          <p id={`${id}-error`} role="alert">
            {error}
          </p>
        </div>
      )}
    </div>
  );
}
