import { render } from "preact";
import { useEffect, useState } from "preact/hooks";
import "../../src/base.css";
import { ChatFrame } from "./ChatFrame.tsx";
import { EarlierTurn, FoldedTurn, type Phase, type Variant } from "./FoldedTurn.tsx";
import "./prototype.css";

const variants = [
  ["quiet", "Fold all work"],
  ["updates", "Keep updates"],
] as const;
const outcomes = [
  ["passed", "Pass"],
  ["failed", "Fail"],
] as const;

function linkedVariant(): Variant {
  return location.hash === "#updates" ? "updates" : "quiet";
}

function Prototype() {
  const [variant, setVariant] = useState(linkedVariant);
  const [phase, setPhase] = useState<Phase>("waiting");
  const [replay, setReplay] = useState(0);

  useEffect(() => {
    const change = () => setVariant(linkedVariant());
    window.addEventListener("hashchange", change);
    return () => window.removeEventListener("hashchange", change);
  }, []);
  useEffect(() => {
    if (phase !== "inspecting" && phase !== "testing") return;
    const timer = window.setTimeout(
      () => setPhase(phase === "inspecting" ? "testing" : "waiting"),
      1400,
    );
    return () => window.clearTimeout(timer);
  }, [phase, replay]);

  function replayTurn() {
    setReplay((last) => last + 1);
    setPhase("inspecting");
  }

  const awaitingReply = phase === "inspecting" || phase === "testing";
  return (
    <div class="fold-prototype">
      <section class="prototype-bar" aria-label="Prototype controls">
        <nav class="prototype-variants" aria-label="Transcript design">
          <span class="prototype-label">Prototype</span>
          {variants.map(([id, title]) => (
            <a key={id} href={`#${id}`} aria-current={variant === id ? "page" : undefined}>
              {title}
            </a>
          ))}
        </nav>
        <div class="prototype-playback" role="group" aria-label="Scenario controls">
          <button type="button" onClick={replayTurn}>
            Replay turn
          </button>
          <span class="prototype-label">Late check</span>
          {outcomes.map(([outcome, title]) => (
            <button
              type="button"
              key={outcome}
              aria-label={`Late check: ${title}`}
              aria-pressed={phase === outcome}
              aria-disabled={awaitingReply}
              onClick={() => {
                if (!awaitingReply) setPhase(outcome);
              }}
            >
              {title}
            </button>
          ))}
        </div>
      </section>
      <ChatFrame busy={awaitingReply || phase === "waiting"} waiting={phase === "waiting"}>
        <EarlierTurn />
        <FoldedTurn key={`${variant}/${replay}`} variant={variant} phase={phase} />
      </ChatFrame>
    </div>
  );
}

render(<Prototype />, document.getElementById("app")!);
