import { useId } from "preact/hooks";
import "./settings-switch.css";

export function SettingsSwitch({
  label,
  checked,
  onToggle,
  disabled = false,
  busy = false,
  valueLabel,
  describedBy,
}: {
  label: string;
  checked: boolean;
  onToggle: () => void;
  disabled?: boolean;
  busy?: boolean;
  valueLabel: string | undefined;
  describedBy: string | undefined;
}) {
  const valueId = useId();
  const descriptionIds = [describedBy, valueLabel ? valueId : null].filter(Boolean).join(" ");
  return (
    <button
      class="settings-switch"
      type="button"
      role="switch"
      aria-label={label}
      aria-checked={checked}
      aria-describedby={descriptionIds || undefined}
      aria-busy={busy || undefined}
      disabled={disabled}
      onClick={onToggle}
    >
      <span class="settings-switch-track" aria-hidden="true">
        <span class="settings-switch-thumb" />
      </span>
      <span class="settings-switch-value" id={valueLabel ? valueId : undefined}>
        {valueLabel ?? (checked ? "On" : "Off")}
      </span>
    </button>
  );
}
