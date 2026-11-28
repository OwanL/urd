import { useId, useLayoutEffect, useRef, useState } from "preact/hooks";
import "../controls/range-input.css";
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
  useLayoutEffect(() => {
    const input = slider.current;
    if (!input) return;
    const finish = () => {
      commit(input.valueAsNumber);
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
        class="range-input"
        min={min}
        max={max}
        step={step}
        value={preview ?? position}
        title={description}
        aria-description={description}
        aria-valuetext={shown}
        aria-describedby={error ? `${id}-error` : undefined}
        disabled={disabled}
        onInput={(event) => setPreview(event.currentTarget.valueAsNumber)}
        onBlur={() => setPreview(null)}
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
