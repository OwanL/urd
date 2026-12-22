/** How one chat's transcript gives way to the next, on a tab switch and after a close. */
import { easing } from "./motion.ts";

/** +1 when the incoming chat sits to the right of the outgoing one. */
export type Direction = -1 | 1;

export type SwitchTransition = {
  readonly id: string;
  readonly name: string;
  readonly summary: string;
  leave(ghost: HTMLElement, direction: Direction, delay: number): void;
  enter(transcript: HTMLElement, direction: Direction, delay: number): void;
};

const fill = "backwards" as const;

export const switchTransitions: readonly SwitchTransition[] = [
  {
    id: "instant",
    name: "Instant",
    summary: "Today’s behaviour: the next chat replaces the last one immediately.",
    leave: (ghost) => ghost.remove(),
    enter: () => {},
  },
  {
    id: "fade",
    name: "Fade",
    summary: "A quick cross-fade.",
    leave: (ghost, _, delay) =>
      void ghost.animate(
        { opacity: [1, 0] },
        { delay, duration: 120, easing: "linear", fill: "both" },
      ),
    enter: (transcript, _, delay) =>
      void transcript.animate(
        { opacity: [0, 1] },
        { delay: delay + 40, duration: 180, easing: easing.out, fill },
      ),
  },
  {
    id: "slide",
    name: "Slide",
    summary: "Chats slide a short way in the direction of the tab you picked.",
    leave: (ghost, direction, delay) =>
      void ghost.animate(
        {
          opacity: [1, 0],
          transform: ["none", `translateX(${-direction * 24}px)`],
        },
        { delay, duration: 150, easing: easing.in, fill: "both" },
      ),
    enter: (transcript, direction, delay) =>
      void transcript.animate(
        {
          opacity: [0, 1],
          transform: [`translateX(${direction * 32}px)`, "none"],
        },
        { delay: delay + 60, duration: 280, easing: easing.out, fill },
      ),
  },
  {
    id: "depth",
    name: "Depth",
    summary: "The old chat sinks back as the new one rises into place.",
    leave: (ghost, _, delay) =>
      void ghost.animate(
        { opacity: [1, 0], transform: ["none", "scale(0.98)"] },
        { delay, duration: 160, easing: easing.in, fill: "both" },
      ),
    enter: (transcript, _, delay) =>
      void transcript.animate(
        {
          opacity: [0, 1],
          transform: ["translateY(10px) scale(1.01)", "none"],
        },
        { delay: delay + 70, duration: 300, easing: easing.out, fill },
      ),
  },
  {
    id: "wipe",
    name: "Wipe",
    summary: "The new chat is revealed by a soft edge travelling across from the tab’s side.",
    // Both sides share one moving edge: the old chat is cut back as the new one is uncovered.
    leave: (ghost, direction, delay) =>
      void ghost.animate(
        {
          clipPath: ["inset(0 0 0 0)", direction > 0 ? "inset(0 100% 0 0)" : "inset(0 0 0 100%)"],
        },
        { delay, duration: 340, easing: easing.inOut, fill: "both" },
      ),
    enter: (transcript, direction, delay) =>
      void transcript.animate(
        {
          clipPath: [direction > 0 ? "inset(0 0 0 100%)" : "inset(0 100% 0 0)", "inset(0 0 0 0)"],
        },
        { delay, duration: 340, easing: easing.inOut, fill },
      ),
  },
  {
    id: "focus",
    name: "Focus pull",
    summary: "The old chat blurs out of focus and the new one sharpens in.",
    leave: (ghost, _, delay) =>
      void ghost.animate(
        { opacity: [1, 0], filter: ["none", "blur(6px)"] },
        { delay, duration: 160, easing: easing.in, fill: "both" },
      ),
    enter: (transcript, _, delay) =>
      void transcript.animate(
        { opacity: [0, 1], filter: ["blur(6px)", "blur(0)"] },
        { delay: delay + 60, duration: 260, easing: easing.out, fill },
      ),
  },
];
