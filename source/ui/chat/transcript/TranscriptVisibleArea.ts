// The port includes the native track beside any pinned dock; the surrounding area
// still ends at the last visible message pixel. Standalone consumers use the port.
export function visibleTranscriptArea(port: HTMLElement): HTMLElement {
  const area = port.parentElement;
  return area?.classList.contains("transcript-viewport") ? area : port;
}
