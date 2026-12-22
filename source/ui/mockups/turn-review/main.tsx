import { render } from "preact";
import { useEffect, useRef, useState } from "preact/hooks";
import "../../src/base.css";
import { ChatFrame } from "../transcript-fold/ChatFrame.tsx";
import { ReviewTurn, type Layout } from "./ReviewTurn.tsx";
import type { LogPosition } from "./EntryBrowser.tsx";
import { WorkInspector } from "./WorkInspector.tsx";
import "./preview.css";

const layouts = [
  { id: "inline", label: "Inline log" },
  { id: "outline", label: "Phase outline" },
  { id: "inspector", label: "Inspector" },
] as const;

function linkedLayout() {
  return layouts.find(({ id }) => `#${id}` === location.hash)?.id;
}

function Preview() {
  const [layout, setLayout] = useState<Layout>(() => linkedLayout() ?? "outline");
  const [open, setOpen] = useState(() => !!linkedLayout());
  const trigger = useRef<HTMLButtonElement>(null);
  const inspectorPosition = useRef<LogPosition>({});
  const inspecting = layout === "inspector" && open;

  useEffect(() => {
    const navigate = () => {
      setLayout(linkedLayout() ?? "outline");
      setOpen(!!linkedLayout());
    };
    window.addEventListener("hashchange", navigate);
    return () => window.removeEventListener("hashchange", navigate);
  }, []);

  function closeInspector() {
    setOpen(false);
    requestAnimationFrame(() => trigger.current?.focus({ preventScroll: true }));
  }

  return (
    <div class="review-surface">
      <div class={`review-stage${inspecting ? " with-inspector" : ""}`}>
        <nav class="layout-picker" aria-label="Compare disclosure designs">
          <span>Compare</span>
          {layouts.map(({ id, label }) => (
            <a
              key={id}
              href={`#${id}`}
              aria-current={layout === id ? "page" : undefined}
              onClick={() => {
                setLayout(id);
                setOpen(true);
              }}
            >
              {label}
            </a>
          ))}
        </nav>
        <div class="review-pane">
          <ChatFrame busy={false} waiting={false} followTail={false}>
            <ReviewTurn
              layout={layout}
              open={open}
              trigger={trigger}
              onToggle={() => setOpen(!open)}
            />
          </ChatFrame>
        </div>
        {inspecting && (
          <WorkInspector position={inspectorPosition.current} onClose={closeInspector} />
        )}
      </div>
    </div>
  );
}

render(<Preview />, document.getElementById("app")!);
