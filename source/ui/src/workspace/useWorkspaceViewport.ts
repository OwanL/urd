import { useLayoutEffect, useRef } from "preact/hooks";

// Some browsers pan and shrink only the visual viewport when the keyboard opens.
// Keep the transcript and composer in one flex layout, without chasing pinch zoom.
export function useWorkspaceViewport() {
  const root = useRef<HTMLElement>(null);
  useLayoutEffect(() => {
    const viewport = window.visualViewport;
    const style = root.current?.style;
    if (!viewport || !style) return;
    const fit = () => {
      // Zoom changes the visible CSS pixels, not the space taken by the keyboard.
      const height = Math.round(viewport.height * viewport.scale);
      const reduced = height < window.innerHeight - 1;
      style.setProperty("--visual-height", reduced ? `${height}px` : "");
      if (!reduced) style.removeProperty("--visual-top");
      else if (viewport.scale === 1) style.setProperty("--visual-top", `${viewport.offsetTop}px`);
    };
    fit();
    window.addEventListener("resize", fit);
    viewport.addEventListener("resize", fit);
    viewport.addEventListener("scroll", fit);
    return () => {
      window.removeEventListener("resize", fit);
      viewport.removeEventListener("resize", fit);
      viewport.removeEventListener("scroll", fit);
    };
  }, []);
  return root;
}
