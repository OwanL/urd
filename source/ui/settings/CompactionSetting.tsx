import { useId, useLayoutEffect, useRef, useState } from "preact/hooks";
import { compactionSlider, compactionSliderPosition } from "../preferences/CompactionTrigger.ts";
import type { CompactionTrigger } from "../preferences/useCompactionTrigger.ts";
import "./compaction-setting.css";

const tokenFormat = new Intl.NumberFormat();

export function CompactionSetting({ tokens, disabled, error, commit }: CompactionTrigger) {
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
  const value = preview ?? tokens;
  const position = compactionSliderPosition(value);
  const label = `${tokenFormat.format(value)} tokens`;
  return (
    <div class="compaction-setting">
      <label htmlFor={id}>Compaction trigger</label>
      <input
        ref={slider}
        id={id}
        class="compaction-slider"
        type="range"
        {...compactionSlider}
        value={position}
        aria-valuetext={label}
        aria-describedby={error ? `${id}-error` : undefined}
        disabled={disabled}
        onInput={(event) => setPreview(event.currentTarget.valueAsNumber)}
        onBlur={() => setPreview(null)}
      />
      <span class="compaction-setting-value" aria-hidden="true">
        {label}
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
