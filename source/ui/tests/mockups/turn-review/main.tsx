import { render } from "preact";
import { useCallback, useEffect, useState } from "preact/hooks";
import "../../../base.css";
import { Icon } from "../../../controls/Icon.tsx";
import { ChatFrame } from "../transcript-fold/ChatFrame.tsx";
import { ReviewTurn, TurnHeader, type LateResult, type Stage } from "./ReviewTurn.tsx";
import "./preview.css";

const playback = {
  prompt: ["inspect", 600],
  inspect: ["warm", 2600],
  warm: ["cold", 2300],
  cold: ["answering", 3400],
  answering: ["answered", 900],
} as const satisfies Record<Exclude<Stage, "answered">, readonly [Stage, number]>;

const scenes = [
  { id: "work", label: "Working", stage: "cold", late: "pending" },
  { id: "answer", label: "Answer", stage: "answered", late: "pending" },
  { id: "pass", label: "Late pass", stage: "answered", late: "passed" },
  { id: "fail", label: "Late fail", stage: "answered", late: "failed" },
] as const;

type Scene = (typeof scenes)[number];

function linkedScene() {
  return scenes.find(({ id }) => location.hash === `#${id}`);
}

function startingPoint(): { stage: Stage; late: LateResult; playing: boolean } {
  const scene = linkedScene();
  const autoplay = !scene && !matchMedia("(prefers-reduced-motion: reduce)").matches;
  return {
    stage: scene?.stage ?? (autoplay ? "inspect" : "cold"),
    late: scene?.late ?? "pending",
    playing: autoplay,
  };
}

function inspectingOutput(transcript: HTMLElement) {
  return !!transcript.querySelector(".review-activity:not([hidden]) details[open]");
}

function EarlierExchange() {
  return (
    <section class="review-context" aria-label="Previous turn">
      <div class="message message-user">When I scroll back in a chat, what gets saved?</div>
      <TurnHeader time="10:41" />
      <div class="message message-assistant">
        The message you’re reading and the offset within it. New replies shouldn’t pull you back to
        the bottom.
      </div>
    </section>
  );
}

function Preview() {
  const [start] = useState(startingPoint);
  const [stage, setStage] = useState<Stage>(start.stage);
  const [late, setLate] = useState<LateResult>(start.late);
  const [playing, setPlaying] = useState(start.playing);
  const [run, setRun] = useState(0);
  const live = stage !== "answered";
  const sceneId =
    live && stage !== "answering"
      ? "work"
      : late === "pending"
        ? "answer"
        : late === "passed"
          ? "pass"
          : "fail";

  useEffect(() => {
    if (!playing || stage === "answered") return;
    const [next, delay] = playback[stage];
    const timer = window.setTimeout(() => {
      setStage(next);
      if (next === "answered") setPlaying(false);
    }, delay);
    return () => window.clearTimeout(timer);
  }, [stage, playing]);

  const jump = useCallback(
    (scene: Scene) => {
      setPlaying(false);
      if (scene.id === "work" && sceneId !== "work") setRun((current) => current + 1);
      setStage(scene.stage);
      setLate(scene.late);
    },
    [sceneId],
  );

  useEffect(() => {
    function navigate() {
      const scene = linkedScene();
      if (scene) jump(scene);
    }
    window.addEventListener("hashchange", navigate);
    return () => window.removeEventListener("hashchange", navigate);
  }, [jump]);

  function togglePlayback() {
    if (!live) {
      setRun(run + 1);
      setStage("prompt");
      setLate("pending");
    }
    setPlaying(!playing);
  }

  const pending = stage === "answered" && late === "pending";
  const playLabel = playing ? "Pause" : live ? "Play" : "Replay";
  return (
    <div class="review-surface">
      <div class="review-pane">
        <ChatFrame busy={live || pending} waiting={pending} holdScroll={inspectingOutput}>
          <EarlierExchange />
          <ReviewTurn key={run} stage={stage} late={late} />
        </ChatFrame>
        <aside class="review-transport" aria-label="Mockup playback">
          <span class="review-caption">Turn preview</span>
          <button class="review-play" type="button" onClick={togglePlayback}>
            {playing || !live ? (
              <Icon name={playing ? "pause" : "refresh"} />
            ) : (
              <svg class="icon" viewBox="0 0 24 24" fill="currentColor" aria-hidden="true">
                <path d="M7 4.5 20 12 7 19.5Z" />
              </svg>
            )}
            {playLabel}
          </button>
          <div class="review-scenes" role="group" aria-label="Preview moments">
            {scenes.map((scene) => (
              <button
                type="button"
                key={scene.id}
                aria-pressed={sceneId === scene.id}
                onClick={() => jump(scene)}
              >
                {scene.label}
              </button>
            ))}
          </div>
        </aside>
      </div>
    </div>
  );
}

render(<Preview />, document.getElementById("app")!);
