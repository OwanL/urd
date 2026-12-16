const idlePath = "M6 4 L20 12 L6 20 L6 12 Z";
const stopPath = "M4.5 4.5 L19.5 4.5 L19.5 19.5 L4.5 19.5 Z";

export function ComposerActionGlyph({ idle }: { idle: boolean }) {
  return (
    <svg class="composer-action-icon" viewBox="0 0 24 24" aria-hidden="true" focusable="false">
      <path class="composer-action-shape" d={idle ? idlePath : stopPath} />
    </svg>
  );
}
