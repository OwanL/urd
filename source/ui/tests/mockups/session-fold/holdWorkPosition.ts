// The virtual transcript may pin to latest both when it writes the row geometry
// and when the browser measures it. Hold the work's natural top, not its sticky
// header, through both steps. A reader's own scroll always takes precedence.
export function holdWorkPosition(
  root: HTMLElement,
  work: HTMLElement,
  top: number,
  motion: Animation | null,
) {
  const messages = root.querySelector(".messages");
  if (!messages) return;
  const restore = () => {
    root.scrollTop += work.getBoundingClientRect().top - top;
  };
  const anchorLayout = () => {
    restore();
    if (!motion || motion.playState === "finished") releaseAfterLayout();
  };
  let measured = new ResizeObserver(anchorLayout);
  const layout = new MutationObserver(() => {
    anchorLayout();
    // A row commit can reattach the viewport's own latest-pin observer. Take
    // our next measurement after that pin, even if the final height is unchanged.
    measured.disconnect();
    measured = new ResizeObserver(anchorLayout);
    measured.observe(messages, { box: "border-box" });
  });
  const intent = new AbortController();
  let frame = 0;
  function releaseAfterLayout() {
    // A final row measure can write the transcript extent in this frame and
    // deliver its resize in the next. Wait for a quiet paint before detaching.
    cancelAnimationFrame(frame);
    frame = requestAnimationFrame(() => {
      frame = requestAnimationFrame(release);
    });
  }
  function release() {
    layout.disconnect();
    measured.disconnect();
    intent.abort();
    cancelAnimationFrame(frame);
    if (motion) motion.onfinish = null;
  }
  restore();
  layout.observe(messages, { attributes: true, attributeFilter: ["style"] });
  measured.observe(messages, { box: "border-box" });
  for (const event of ["wheel", "pointerdown", "keydown"])
    root.addEventListener(event, release, { passive: true, signal: intent.signal });
  if (motion) motion.onfinish = releaseAfterLayout;
  return release;
}
