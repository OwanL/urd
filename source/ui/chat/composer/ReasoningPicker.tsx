import "../../controls/selector.css";
import type { TargetedKeyboardEvent } from "preact";
import { useId, useLayoutEffect, useRef, useState } from "preact/hooks";
import { Icon } from "../../controls/Icon.tsx";
import { Popover, scrollOptionIntoView } from "../../controls/Popover.tsx";
import { Tooltip } from "../../controls/Tooltip.tsx";
import type { ReasoningEffort } from "../../providers/models/ReasoningEfforts.ts";

interface ReasoningPickerProps {
  effort: string | null;
  options: readonly ReasoningEffort[];
  onChange: (effort: ReasoningEffort) => void;
  showTooltip?: boolean;
  disabled: boolean;
}

export function effortLabel(effort: string): string {
  switch (effort) {
    case "none":
      return "None";
    case "minimal":
      return "Minimal";
    case "low":
      return "Low";
    case "medium":
      return "Medium";
    case "high":
      return "High";
    case "extraHigh":
      return "Extra high";
    case "max":
      return "Max";
    default:
      return effort;
  }
}

export function ReasoningPicker({
  effort: selectedEffort,
  options,
  onChange,
  showTooltip = true,
  disabled,
}: ReasoningPickerProps) {
  const effort = selectedEffort ?? "high";
  const id = useId();
  const trigger = useRef<HTMLButtonElement>(null);
  const activeOption = useRef<HTMLButtonElement>(null);
  const [open, setOpen] = useState(false);
  const [activeIndex, setActiveIndex] = useState(0);
  const expanded = open && !disabled;
  const efforts = [...new Set(options)];
  const unknownEffort = !efforts.some((value) => value === effort);
  const choices = [
    ...(unknownEffort ? [{ value: effort, disabled: true as const }] : []),
    ...efforts.map((value) => ({ value, disabled: false as const })),
  ];

  useLayoutEffect(() => {
    if (disabled) setOpen(false);
  }, [disabled]);

  useLayoutEffect(() => {
    if (!expanded) return;
    activeOption.current?.focus({ preventScroll: true });
    scrollOptionIntoView(activeOption.current);
  }, [expanded, activeIndex]);

  function show() {
    if (disabled) return;
    const selected = choices.findIndex((choice) => choice.value === effort && !choice.disabled);
    setActiveIndex(Math.max(0, selected));
    setOpen(true);
  }

  function choose(value: ReasoningEffort) {
    if (disabled) return;
    setOpen(false);
    trigger.current?.focus({ preventScroll: true });
    onChange(value);
  }

  function navigate(event: TargetedKeyboardEvent<HTMLButtonElement>, index: number) {
    if (event.key === "Tab") {
      // Forward Tab leaves naturally; Shift+Tab returns to the preceding trigger.
      if (event.shiftKey) {
        event.preventDefault();
        setOpen(false);
        trigger.current?.focus({ preventScroll: true });
      }
      return;
    }
    if (!["ArrowDown", "ArrowUp", "Home", "End"].includes(event.key)) return;
    event.preventDefault();
    const available = choices.flatMap((choice, index) => (choice.disabled ? [] : [index]));
    const current = available.indexOf(index);
    const next =
      event.key === "Home"
        ? 0
        : event.key === "End"
          ? available.length - 1
          : (current + (event.key === "ArrowDown" ? 1 : -1) + available.length) % available.length;
    setActiveIndex(available[next]!);
  }

  return (
    <div class="reasoning-picker">
      <Tooltip content="Reasoning effort" disabled={expanded || !showTooltip}>
        <button
          ref={trigger}
          class="selector reasoning-picker-trigger"
          type="button"
          disabled={disabled}
          aria-label={`Reasoning effort: ${effortLabel(effort)}`}
          aria-haspopup="listbox"
          aria-expanded={expanded}
          aria-controls={expanded ? id : undefined}
          onClick={() => (expanded ? setOpen(false) : show())}
          onKeyDown={(event) => {
            if (event.key !== "ArrowDown" && event.key !== "ArrowUp") return;
            event.preventDefault();
            show();
          }}
        >
          <span>{effortLabel(effort)}</span>
          <Icon name="chevron" />
        </button>
      </Tooltip>
      {expanded && (
        <Popover
          anchor={trigger}
          initialFocus={activeOption}
          id={id}
          class="reasoning-picker-popover"
          placement="above"
          role="listbox"
          label="Reasoning effort"
          onClose={() => setOpen(false)}
        >
          {choices.map((choice, index) => (
            <button
              key={`effort:${choice.value}`}
              ref={index === activeIndex ? activeOption : null}
              class={`reasoning-picker-option${index === activeIndex ? " is-active" : ""}`}
              type="button"
              role="option"
              aria-selected={choice.value === effort}
              disabled={choice.disabled}
              tabIndex={index === activeIndex ? 0 : -1}
              onFocus={() => setActiveIndex(index)}
              onKeyDown={(event) => navigate(event, index)}
              onClick={() => {
                if (!choice.disabled) choose(choice.value);
              }}
            >
              <span>{effortLabel(choice.value)}</span>
              {choice.value === effort && <Icon name="check" />}
            </button>
          ))}
        </Popover>
      )}
    </div>
  );
}
