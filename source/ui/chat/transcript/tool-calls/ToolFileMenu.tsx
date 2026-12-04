export function ToolFileMenu({
  shownMenuMessage,
  onCopy,
  onReveal,
}: {
  shownMenuMessage: string | null;
  onCopy: () => void;
  onReveal: () => void;
}) {
  return (
    <>
      <button type="button" role="menuitem" onClick={onCopy}>
        Copy path
      </button>
      <button type="button" role="menuitem" onClick={onReveal}>
        Reveal in Explorer
      </button>
      {shownMenuMessage && (
        <p class="tool-file-menu-error" role="status">
          {shownMenuMessage}
        </p>
      )}
    </>
  );
}
