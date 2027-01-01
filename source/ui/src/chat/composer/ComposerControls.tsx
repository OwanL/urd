import type { ComponentChildren } from "preact";
import "./composer.css";

interface ComposerControlsProps {
  selections: ComponentChildren;
  actions: ComponentChildren;
  indicators: ComponentChildren;
}

export function ComposerControls({ selections, actions, indicators }: ComposerControlsProps) {
  return (
    <div class="composer-controls">
      <div class="composer-selections">{selections}</div>
      <div class="composer-accounting">{indicators}</div>
      <div class="composer-actions">{actions}</div>
    </div>
  );
}
