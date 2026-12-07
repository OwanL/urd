/** Close concepts. Each plays on ghosts of the departing tab (and transcript) and says when the strip and next chat should move. */
import { springEasing } from "../../../controls/SpringEasing.ts";
import { centre, check, decoration, easing, pointAt } from "./motion.ts";
import { playCloseTally, tallyPress, tallyPressFrames } from "./TallyClose.ts";
import { place, transcriptArea, type Timing } from "./Stage.ts";

export type CloseScene = {
  /** Overlay owning this close's decorations; it clears itself when they finish. */
  readonly layer: HTMLElement;
  /** Ghost of the closed tab, over its old position. */
  readonly tab: HTMLElement;
  readonly closeButton: DOMRect;
  /** Ghost of the closed chat's transcript, when it was the one on screen. */
  readonly transcript: HTMLElement | null;
};

export type ClosePlan = {
  /** How the neighbouring tabs close the space. */
  readonly gap: Timing;
  /** When the next chat starts to appear. */
  readonly handoff: number;
  /** When the moment lands; the optional chime plays here. */
  readonly impact: number;
  /** Whether the concept animates the transcript ghost itself. */
  readonly ownsTranscript?: boolean;
};

export type CloseConcept = {
  readonly id: string;
  readonly name: string;
  readonly summary: string;
  play(scene: CloseScene): ClosePlan;
};

const forwards = "forwards" as const;
const both = "both" as const;
const gapMotion = { duration: 480, easing: easing.gap };

function burst(layer: HTMLElement, x: number, y: number, count: number, reach: number, delay = 0) {
  for (let index = 0; index < count; index++) {
    const angle = (index / count) * Math.PI * 2 + (Math.random() - 0.5) * 0.5;
    const distance = reach * (0.75 + Math.random() * 0.5);
    const dot = pointAt(layer, "spark", x, y);
    dot.animate(
      {
        transform: [
          "translate(-50%, -50%) scale(1)",
          `translate(calc(-50% + ${Math.cos(angle) * distance}px), calc(-50% + ${Math.sin(angle) * distance}px)) scale(0.2)`,
        ],
        opacity: [1, 0],
      },
      {
        delay,
        duration: 380 + (index % 3) * 60,
        easing: easing.out,
        fill: forwards,
      },
    );
  }
}

const fadeOut = (element: Element, delay: number, duration: number, transform = "none") =>
  element.animate(
    { opacity: [1, 0], transform: ["none", transform] },
    { delay, duration, easing: easing.in, fill: forwards },
  );

/** Folds the tab towards its left edge while its neighbours spring in behind it. */
function tuck(tab: HTMLElement, delay: number): Timing {
  tab.style.transformOrigin = "left center";
  tab.animate(
    { transform: ["none", "scaleX(0.3)"], opacity: [1, 0] },
    { delay, duration: 240, easing: easing.out, fill: forwards },
  );
  return { delay, ...gapMotion };
}

function playTally({ layer, tab }: CloseScene, elastic = false): ClosePlan {
  const impact = playCloseTally(layer, tab.getBoundingClientRect(), elastic);
  if (elastic) tab.animate(tallyPressFrames, tallyPress);
  else fadeOut(tab, 0, 200, "scale(0.6, 0.3)");
  return {
    gap: { delay: elastic ? 115 : 100, ...gapMotion },
    handoff: elastic ? 90 : 120,
    impact,
  };
}

export const closeConcepts: readonly CloseConcept[] = [
  {
    id: "today",
    name: "Today",
    summary: "Reference: the tab vanishes and its neighbours jump into the gap.",
    play: ({ tab }) => {
      tab.remove();
      return {
        gap: { delay: 0, duration: 0, easing: "linear" },
        handoff: 0,
        impact: 0,
      };
    },
  },
  {
    id: "plain",
    name: "Plain",
    summary: "Baseline polish only: the tab fades and its neighbours ease into the gap.",
    play: ({ tab }) => {
      fadeOut(tab, 0, 140, "scale(0.96)");
      return {
        gap: { delay: 0, duration: 220, easing: easing.out },
        handoff: 0,
        impact: 0,
      };
    },
  },
  {
    id: "seal",
    name: "Seal",
    summary:
      "A green check draws across the tab with a brief glow, then the tab tucks away and its neighbours spring into the gap.",
    play: ({ tab }) => {
      const seal = decoration(tab, "seal-check", check);
      seal
        .querySelector("path")!
        .animate(
          { strokeDashoffset: [1, 0] },
          { delay: 40, duration: 240, easing: easing.out, fill: both },
        );
      tab
        .querySelector(".tab-label")
        ?.animate({ opacity: [1, 0.15] }, { duration: 180, fill: forwards });
      tab
        .querySelector(".tab-end-slot")
        ?.animate({ opacity: [1, 0] }, { duration: 120, fill: forwards });
      tab.animate(
        [
          {},
          {
            offset: 0.45,
            borderColor: "#5f8f69",
            boxShadow: "0 0 0 3px rgb(120 200 140 / 0.12), 0 0 18px rgb(120 200 140 / 0.22)",
          },
          { borderColor: "#5f8f69", boxShadow: "0 0 0 0 rgb(120 200 140 / 0)" },
        ],
        { duration: 520, fill: forwards },
      );
      return { gap: tuck(tab, 420), handoff: 280, impact: 220 };
    },
  },
  {
    id: "sparks",
    name: "Sparks",
    summary: "A small burst of sparks from the close button as the tab dissolves.",
    play: ({ layer, tab, closeButton }) => {
      const [x, y] = centre(closeButton);
      pointAt(layer, "spark-flash", x, y).animate(
        {
          transform: ["translate(-50%, -50%) scale(0.4)", "translate(-50%, -50%) scale(3)"],
          opacity: [0.5, 0],
        },
        { duration: 300, easing: easing.out, fill: both },
      );
      burst(layer, x, y, 10, 30);
      fadeOut(tab, 30, 220, "scale(0.94)");
      return { gap: { delay: 90, ...gapMotion }, handoff: 120, impact: 0 };
    },
  },
  {
    id: "file",
    name: "File away",
    summary:
      "The chat shrinks up into its tab like a card being filed, the tab gulps it and pops away.",
    play: ({ tab, transcript }) => {
      const target = tab.getBoundingClientRect();
      let arrival = 0;
      if (transcript) {
        arrival = 380;
        const from = transcript.getBoundingClientRect();
        transcript.classList.add("is-card");
        const dx = target.left - from.left;
        const dy = target.top - from.top;
        transcript.animate(
          [
            { transform: "none", opacity: 1 },
            {
              offset: 0.3,
              transform: `translate(${dx * 0.08}px, ${dy * 0.06}px) scale(0.94)`,
              opacity: 1,
            },
            {
              transform: `translate(${dx}px, ${dy}px) scale(${target.width / from.width}, ${target.height / from.height})`,
              opacity: 0.1,
            },
          ],
          { duration: 440, easing: easing.inOut, fill: forwards },
        );
      }
      tab.animate(
        [
          { transform: "none" },
          { offset: 0.35, transform: "scale(1.09)", background: "#353535" },
          { transform: "scale(0.7)", opacity: 0 },
        ],
        { delay: arrival, duration: 320, easing: easing.out, fill: forwards },
      );
      return {
        gap: { delay: arrival + 180, ...gapMotion },
        handoff: transcript ? 200 : 0,
        impact: arrival,
        ownsTranscript: true,
      };
    },
  },
  {
    id: "ripple",
    name: "Ripple",
    summary:
      "Soft rings of light spread from the tab along the bar, and a faint sheen passes over the next chat.",
    play: ({ layer, tab }) => {
      const rect = tab.getBoundingClientRect();
      const [x, y] = centre(rect);
      for (const [delay, peak] of [
        [0, 0.8],
        [120, 0.4],
      ] as const) {
        const ring = decoration(layer, "ripple-ring");
        place(ring, rect);
        const width = Math.max(rect.width * 2.6, 420);
        const height = rect.height * 2.2;
        ring.animate(
          {
            left: [`${rect.left}px`, `${x - width / 2}px`],
            top: [`${rect.top}px`, `${y - height / 2}px`],
            width: [`${rect.width}px`, `${width}px`],
            height: [`${rect.height}px`, `${height}px`],
            opacity: [0, peak, 0],
            offset: [0, 0.06, 1],
          },
          { delay, duration: 700, easing: easing.out, fill: both },
        );
      }
      const area = transcriptArea();
      if (area) {
        const sheen = decoration(layer, "ripple-sheen");
        place(sheen, area.getBoundingClientRect());
        sheen.animate(
          { backgroundPosition: ["100% 0", "0% 0"] },
          { delay: 140, duration: 800, easing: easing.inOut, fill: both },
        );
      }
      fadeOut(tab, 0, 240, "scale(0.96)");
      return {
        gap: { delay: 60, duration: 420, easing: easing.settle },
        handoff: 80,
        impact: 0,
      };
    },
  },
  {
    id: "shine",
    name: "Shine & lift",
    summary: "A streak of light crosses the tab, which then lifts up and away.",
    play: ({ tab }) => {
      const streak = decoration(tab, "shine-streak");
      streak.animate(
        {
          transform: [
            "translateX(-100%) skewX(-20deg)",
            "translateX(calc(var(--width) + 100%)) skewX(-20deg)",
          ],
        },
        { duration: 440, easing: easing.inOut, fill: both },
      );
      tab.style.setProperty("--width", `${tab.getBoundingClientRect().width}px`);
      tab.querySelector(".tab-title")?.animate([{}, { color: "#ffffff" }, {}], { duration: 440 });
      fadeOut(tab, 380, 260, "translateY(-14px)");
      return { gap: { delay: 420, ...gapMotion }, handoff: 320, impact: 200 };
    },
  },
  {
    id: "stamp",
    name: "Done stamp",
    summary:
      "A small DONE stamp lands on the tab with a little give, holds for a beat, then both drop away.",
    play: ({ layer, tab }) => {
      const [x, y] = centre(tab.getBoundingClientRect());
      const stamp = pointAt(layer, "done-stamp", x, y, "Done");
      const at = (transform: string) => `translate(-50%, -50%) rotate(-7deg) ${transform}`;
      stamp.animate(
        { transform: [at("scale(2.4)"), at("scale(1)")], opacity: [0, 1] },
        { duration: 160, easing: easing.in, fill: both },
      );
      tab
        .querySelector(".tab-label")
        ?.animate({ opacity: [1, 0.3] }, { delay: 160, duration: 120, fill: both });
      tab
        .querySelector(".tab-end-slot")
        ?.animate({ opacity: [1, 0] }, { duration: 120, fill: forwards });
      tab.animate(
        [{ transform: "none" }, { offset: 0.35, transform: "scale(0.95)" }, { transform: "none" }],
        {
          delay: 160,
          duration: 220,
          easing: easing.out,
        },
      );
      stamp.animate(
        {
          transform: [at("scale(1)"), at("translateY(8px) scale(1)")],
          opacity: [1, 0],
        },
        { delay: 620, duration: 160, easing: easing.in, fill: forwards },
      );
      fadeOut(tab, 620, 160, "translateY(6px)");
      return { gap: { delay: 660, ...gapMotion }, handoff: 460, impact: 160 };
    },
  },
  {
    id: "pop",
    name: "Squash & pop",
    summary: "The tab squashes like a pressed bubble, pops, and flicks out a few specks.",
    play: ({ layer, tab }) => {
      const rect = tab.getBoundingClientRect();
      tab.animate(
        [
          { transform: "none" },
          { offset: 0.4, transform: "scale(1.04, 0.78)" },
          { offset: 0.65, transform: "scale(1.1)", opacity: 1 },
          { transform: "scale(0.2)", opacity: 0 },
        ],
        { duration: 340, easing: "ease-in-out", fill: forwards },
      );
      for (const [fx, fy, dx, dy] of [
        [0, 0.5, -12, 0],
        [1, 0.5, 12, 0],
        [0.25, 0, -5, -10],
        [0.75, 0, 5, -10],
        [0.25, 1, -5, 10],
        [0.75, 1, 5, 10],
      ] as const) {
        pointAt(layer, "spark", rect.left + rect.width * fx, rect.top + rect.height * fy).animate(
          {
            transform: [
              "translate(-50%, -50%)",
              `translate(calc(-50% + ${dx}px), calc(-50% + ${dy}px)) scale(0.3)`,
            ],
            opacity: [1, 0],
          },
          { delay: 220, duration: 320, easing: easing.out, fill: forwards },
        );
      }
      return { gap: { delay: 240, ...gapMotion }, handoff: 200, impact: 220 };
    },
  },
  {
    id: "tally",
    name: "Tally",
    summary: "The tab condenses into a dot that arcs into a “done today” counter, which ticks up.",
    play: playTally,
  },
  {
    id: "evaporate",
    name: "Evaporate",
    summary:
      "The title’s letters drift up and blur away one after another, then the empty tab fades.",
    play: ({ tab }) => {
      const title = tab.querySelector(".tab-title");
      const letters = [...(title?.textContent ?? "")];
      title?.replaceChildren(
        ...letters.map((letter) => {
          const span = document.createElement("span");
          span.className = "evaporate-letter";
          span.textContent = letter;
          return span;
        }),
      );
      const stagger = Math.min(16, 320 / Math.max(letters.length, 1));
      for (const [index, letter] of [...(title?.children ?? [])].entries())
        letter.animate(
          {
            opacity: [1, 0],
            transform: ["none", `translate(${((index % 3) - 1) * 2}px, -9px)`],
            filter: ["blur(0)", "blur(3px)"],
          },
          {
            delay: index * stagger,
            duration: 380,
            easing: easing.out,
            fill: both,
          },
        );
      tab
        .querySelector(".tab-end-slot")
        ?.animate({ opacity: [1, 0] }, { duration: 140, fill: forwards });
      const spread = letters.length * stagger;
      fadeOut(tab, spread * 0.7, 260);
      return {
        gap: { delay: spread * 0.7 + 60, duration: 440, easing: easing.settle },
        handoff: spread * 0.5,
        impact: 0,
      };
    },
  },
  {
    id: "ring",
    name: "Completion ring",
    summary: "A ring winds around the close button, closes into a check, then the tab folds away.",
    play: ({ layer, tab, closeButton }) => {
      const [x, y] = centre(closeButton);
      const ring = pointAt(
        layer,
        "completion-ring",
        x,
        y,
        '<svg viewBox="0 0 24 24" aria-hidden="true"><circle cx="12" cy="12" r="10" pathLength="1"/><path d="M7.5 12.5l3 3 6-7" pathLength="1"/></svg>',
      );
      ring
        .querySelector("circle")!
        .animate({ strokeDashoffset: [1, 0] }, { duration: 320, easing: easing.inOut, fill: both });
      tab
        .querySelector(".close-tab")
        ?.animate({ opacity: [1, 0] }, { delay: 260, duration: 80, fill: forwards });
      ring
        .querySelector("path")!
        .animate(
          { strokeDashoffset: [1, 0] },
          { delay: 320, duration: 180, easing: easing.out, fill: both },
        );
      ring.animate(
        [
          { transform: "translate(-50%, -50%)" },
          { offset: 0.4, transform: "translate(-50%, -50%) scale(1.2)" },
          { transform: "translate(-50%, -50%) scale(1)" },
        ],
        { delay: 320, duration: 260, easing: easing.out },
      );
      ring.animate({ opacity: [1, 0] }, { delay: 620, duration: 200, fill: forwards });
      return { gap: tuck(tab, 620), handoff: 440, impact: 320 };
    },
  },
  {
    id: "thud",
    name: "Thud",
    summary:
      "A tactile press: the tab drops away and the whole window gives a tiny downward bump, like a key bottoming out.",
    play: ({ tab }) => {
      fadeOut(tab, 0, 150, "translateY(6px) scale(0.97)");
      document
        .querySelector(".workspace")
        ?.animate(
          [
            { transform: "none" },
            { offset: 0.25, transform: "translateY(2px)" },
            { transform: "none" },
          ],
          { delay: 120, duration: 300, easing: springEasing(0.4) },
        );
      return {
        gap: { delay: 120, ...gapMotion },
        handoff: 140,
        impact: 130,
      };
    },
  },
  {
    id: "tally-thud",
    name: "Tally & thud",
    summary:
      "The tab presses down and flicks a dot into the tally. The counter bounces as it ticks up, without moving the chat.",
    play: (scene) => playTally(scene, true),
  },
];

/** The reduced-motion version of every concept. */
export const quietClose: CloseConcept["play"] = ({ tab }) => {
  tab.animate({ opacity: [1, 0] }, { duration: 120, fill: forwards });
  return {
    gap: { delay: 0, duration: 0, easing: "linear" },
    handoff: 0,
    impact: 0,
  };
};
