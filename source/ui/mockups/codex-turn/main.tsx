import { render } from "preact";
import { useCallback, useEffect, useState } from "preact/hooks";
import "../../src/base.css";
import { ChatFrame } from "../transcript-fold/ChatFrame.tsx";
import "../transcript-fold/prototype.css";
import { ReferenceTurn, TextOnlyTurn, type Moment } from "./ReferenceTurn.tsx";
import "./preview.css";

const sequence = ["prompt", "explore", "test", "answering", "answered"] as const;
const delay = { prompt: 650, explore: 2400, test: 3200, answering: 800 } as const;

function Preview() {
  const [moment, setMoment] = useState<Moment>(location.hash === "#replay" ? "prompt" : "answered");
  const [playing, setPlaying] = useState(location.hash === "#replay");
  const [run, setRun] = useState(0);
  const live = moment !== "answered" && moment !== "passed" && moment !== "failed";

  const advance = useCallback(() => {
    if (!live) return;
    const next = sequence[sequence.indexOf(moment) + 1]!;
    setMoment(next);
    if (next === "answered") setPlaying(false);
  }, [live, moment]);
  useEffect(() => {
    if (!playing || !live) return;
    const timer = window.setTimeout(advance, delay[moment]);
    return () => window.clearTimeout(timer);
  }, [advance, live, moment, playing]);

  function play() {
    if (live) {
      setPlaying(!playing);
      return;
    }
    setRun(run + 1);
    setMoment("prompt");
    setPlaying(true);
  }

  return (
    <div class="fold-prototype codex-preview">
      <section class="prototype-bar" aria-label="Prototype controls">
        <div class="prototype-playback" role="group" aria-label="Turn playback">
          <span class="prototype-label">Preview</span>
          <button type="button" onClick={play}>
            {live ? (playing ? "Pause" : "Resume") : "Replay turn"}
          </button>
          <button
            type="button"
            disabled={!live}
            onClick={() => {
              setPlaying(false);
              advance();
            }}
          >
            Step
          </button>
        </div>
        <label class="late-return-control">
          Late check
          <select
            aria-label="Late check result"
            disabled={live}
            value={live ? "answered" : moment}
            onChange={({ currentTarget }) => {
              const result = currentTarget.value;
              if (result === "answered" || result === "passed" || result === "failed")
                setMoment(result);
            }}
          >
            <option value="answered">Pending</option>
            <option value="passed">Pass</option>
            <option value="failed">Fail</option>
          </select>
        </label>
      </section>
      <ChatFrame busy={live || moment === "answered"} waiting={moment === "answered"}>
        <div
          onFocusIn={({ target }) => {
            if (playing && target instanceof Element && target.closest("button,summary"))
              setPlaying(false);
          }}
        >
          <TextOnlyTurn />
          <ReferenceTurn key={run} moment={moment} />
        </div>
      </ChatFrame>
    </div>
  );
}

render(<Preview />, document.getElementById("app")!);
