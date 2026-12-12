// Measure the enclosing viewport, including its scrollbar gutter. Standalone consumers use the port.
export function visibleTranscriptArea(port: HTMLElement): HTMLElement {
  const area = port.parentElement;
  return area?.classList.contains("transcript-viewport") ? area : port;
}
