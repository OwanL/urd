import { render } from "preact";
import { useEffect, useLayoutEffect, useRef, useState } from "preact/hooks";
import "../../src/base.css";
import { ChatFrame } from "../transcript-fold/ChatFrame.tsx";
import { FoldedBody } from "../session-fold/FoldedBody.tsx";
import { closeConcepts, quietClose, type CloseConcept } from "./Concepts.ts";
import {
  prefersReducedMotion,
  startMotionPreference,
} from "../../src/preferences/MotionPreference.ts";
import { chime } from "./motion.ts";
import { sessions, type Session } from "./Scenario.ts";
import {
  closeGap,
  finishMotion,
  measureTabs,
  MotionStage,
  tabElement,
  transcriptArea,
} from "./Stage.ts";
import { switchTransitions, type Direction, type SwitchTransition } from "./Switches.ts";
import "../work-studies/studio.css";
import "./close-studio.css";

const owner = "preview.session-close.v1";
const url = new URL(location.href);
const choose = <T extends { id: string }>(list: readonly T[], key: string, fallback: T) =>
  list.find(({ id }) => id === url.searchParams.get(key)) ?? fallback;
const fade = switchTransitions.find(({ id }) => id === "fade")!;

type Pending =
  | {
      kind: "switch";
      stage: MotionStage;
      outgoing: HTMLElement | null;
      from: DOMRect | undefined;
      direction: Direction;
    }
  | {
      kind: "close";
      stage: MotionStage;
      tab: HTMLElement;
      closeButton: DOMRect;
      transcript: HTMLElement | null;
      before: Map<string, DOMRect>;
      from: DOMRect;
      direction: Direction;
    };

function Studio() {
  const [open, setOpen] = useState<readonly Session[]>(sessions);
  const [activeId, setActiveId] = useState<string | null>(sessions[0]!.id);
  const [concept, setConcept] = useState<CloseConcept>(
    choose(closeConcepts, "close", closeConcepts[2]!),
  );
  const [transition, setTransition] = useState<SwitchTransition>(
    choose(switchTransitions, "switch", fade),
  );
  const [glide, setGlide] = useState(url.searchParams.get("glide") !== "off");
  const [sound, setSound] = useState(false);
  const [quiet, setQuiet] = useState(prefersReducedMotion);
  const [lastClosed, setLastClosed] = useState<{
    session: Session;
    index: number;
    active: boolean;
  } | null>(null);
  const pending = useRef<Pending | null>(null);
  const replayTimer = useRef<ReturnType<typeof setTimeout>>(undefined);

  // Follow the motion preference, whether the system or the preview toggle changes it.
  useEffect(() => {
    const observer = new MutationObserver(() => setQuiet(prefersReducedMotion()));
    observer.observe(document.documentElement, { attributeFilter: ["data-reduced-motion"] });
    return () => observer.disconnect();
  }, []);

  // Runs after every render; only a render caused by a switch or close has a pending transition.
  useLayoutEffect(() => {
    const next = pending.current;
    if (!next) return;
    pending.current = null;
    const handoff = quiet ? fade : transition;
    if (next.kind === "switch") {
      if (glide && !quiet && next.from) next.stage.glideHighlight(next.from);
      if (next.outgoing) handoff.leave(next.outgoing, next.direction, 0);
      const area = transcriptArea();
      if (area) handoff.enter(area, next.direction, 0);
    } else {
      // Measure the incoming highlight before the tabs start sliding.
      if (glide && !quiet && next.transcript) next.stage.glideHighlight(next.from);
      const plan = (quiet ? quietClose : concept.play)({
        ...next,
        layer: next.stage.layer,
      });
      closeGap(next.before, plan.gap);
      if (next.transcript && !plan.ownsTranscript)
        handoff.leave(next.transcript, next.direction, plan.handoff);
      const area = transcriptArea();
      if (area && next.transcript) handoff.enter(area, next.direction, plan.handoff);
      if (sound) setTimeout(chime, plan.impact);
    }
    next.stage.retire();
  });

  const indexOf = (id: string | null) => open.findIndex((session) => session.id === id);

  function openChat(id: string) {
    if (id === activeId) return;
    finishMotion();
    const stage = new MotionStage();
    pending.current = {
      kind: "switch",
      stage,
      outgoing: stage.ghostTranscript(),
      from: activeId ? tabElement(activeId)?.getBoundingClientRect() : undefined,
      direction: indexOf(id) > indexOf(activeId) ? 1 : -1,
    };
    setActiveId(id);
  }

  function close(id: string) {
    const index = indexOf(id);
    const element = tabElement(id);
    if (index < 0 || !element) return;
    // Measure the settled layout, not one still moving from the last close.
    finishMotion();
    const active = id === activeId;
    const remaining = open.filter((session) => session.id !== id);
    const successor = remaining[index] ?? remaining[index - 1];
    const stage = new MotionStage();
    const from = element.getBoundingClientRect();
    pending.current = {
      kind: "close",
      stage,
      before: measureTabs(),
      from,
      closeButton: element.querySelector(".close-tab")?.getBoundingClientRect() ?? from,
      tab: stage.ghostTab(element),
      transcript: active ? stage.ghostTranscript() : null,
      direction: remaining[index] ? 1 : -1,
    };
    setLastClosed({ session: open[index]!, index, active });
    setOpen(remaining);
    if (active) setActiveId(successor?.id ?? null);
  }

  function replay() {
    if (!lastClosed) return;
    const { session, index, active } = lastClosed;
    setOpen((list) => [...list.slice(0, index), session, ...list.slice(index)]);
    if (active) setActiveId(session.id);
    clearTimeout(replayTimer.current);
    replayTimer.current = setTimeout(
      () => document.getElementById(`tab-${session.id}`) && closeRef.current(session.id),
      450,
    );
  }
  const closeRef = useRef(close);
  closeRef.current = close;

  function reset() {
    clearTimeout(replayTimer.current);
    finishMotion();
    setOpen(sessions);
    setActiveId(sessions[0]!.id);
    setLastClosed(null);
  }

  function remember(key: string, value: string) {
    const next = new URL(location.href);
    next.searchParams.set(key, value);
    history.replaceState(null, "", next);
  }

  const active = open.find((session) => session.id === activeId);
  return (
    <div class="study-studio close-studio">
      <header class="study-tools">
        <span class="study-title">Close</span>
        <div class="study-picker" role="group" aria-label="Close concept">
          {closeConcepts.map((choice, index) => (
            <button
              type="button"
              key={choice.id}
              title={choice.summary}
              aria-pressed={choice === concept}
              onClick={() => {
                setConcept(choice);
                remember("close", choice.id);
              }}
            >
              <span class="study-letter">{String.fromCharCode(65 + index)}</span> {choice.name}
            </button>
          ))}
        </div>
        <span class="study-title">Switch</span>
        <div class="study-picker" role="group" aria-label="Switch transition">
          {switchTransitions.map((choice) => (
            <button
              type="button"
              key={choice.id}
              title={choice.summary}
              aria-pressed={choice === transition}
              onClick={() => {
                setTransition(choice);
                remember("switch", choice.id);
              }}
            >
              {choice.name}
            </button>
          ))}
        </div>
        <div class="study-picker" role="group" aria-label="Options">
          <button
            type="button"
            title="The active-tab highlight slides to the chat you open."
            aria-pressed={glide}
            onClick={() => {
              setGlide(!glide);
              remember("glide", glide ? "off" : "on");
            }}
          >
            Glide
          </button>
          <button
            type="button"
            title="A quiet chime as each close lands."
            aria-pressed={sound}
            onClick={() => setSound(!sound)}
          >
            Sound
          </button>
          <button
            type="button"
            title="Preview what people who reduce motion would see."
            aria-pressed={quiet}
            onClick={() => document.documentElement.toggleAttribute("data-reduced-motion", !quiet)}
          >
            Reduced motion
          </button>
        </div>
        <div class="study-picker study-actions">
          <button
            type="button"
            disabled={!lastClosed || open.includes(lastClosed.session)}
            onClick={replay}
          >
            Replay close
          </button>
          <button type="button" onClick={reset}>
            Reset chats
          </button>
        </div>
        <p class="study-summary">
          {concept.name}: {concept.summary} Switching: {transition.summary}
        </p>
      </header>
      <ChatFrame
        busy={false}
        waiting={false}
        strip={{
          tabs: open.map(({ id, title }) => ({
            id,
            title,
            pinned: false,
            status: "idle",
            closeAvailable: true,
            snoozeAvailable: false,
            closing: false,
          })),
          activeId,
          onOpen: openChat,
          onClose: async (id) => close(id),
        }}
      >
        {active?.turns.map((turn) => (
          <FoldedBody key={`${active.id}/${turn.id}`} turn={turn} sessionId={active.id} />
        ))}
      </ChatFrame>
    </div>
  );
}

const root = document.getElementById("app")!;
if (
  Object.keys(sessionStorage).some((key) => key.startsWith("urd.")) &&
  !sessionStorage.getItem(owner)
) {
  root.textContent = "Open this preview on its own loopback port, separate from your workspace.";
} else {
  sessionStorage.setItem(owner, "1");
  startMotionPreference();
  render(<Studio />, root);
}
