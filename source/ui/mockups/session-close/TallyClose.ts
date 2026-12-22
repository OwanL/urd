import { centre, check, decoration, easing, pointAt } from "./motion.ts";
import "../../src/workspace/tabs/tab-close-tally.css";

let tally = 2; // Pretend a couple of chats were already closed today.
const both = "both" as const;
const forwards = "forwards" as const;

export const tallyPress = { duration: 155, fill: forwards };
export const tallyPressFrames: Keyframe[] = [
  { transform: "none", opacity: 1, easing: easing.out },
  { offset: 0.36, transform: "translateY(3px) scale(0.97, 0.86)", opacity: 1 },
  { offset: 0.7, transform: "translateY(3px) scale(0.22, 0.55)", opacity: 0.9 },
  { transform: "translateY(3px) scale(0.06, 0.3)", opacity: 0 },
];

/** Play the simulated tally beside New chat and return the dot's arrival time. */
export function playCloseTally(layer: HTMLElement, from: DOMRect, elastic: boolean): number {
  const count = ++tally;
  const chip = decoration(
    layer,
    "tally-chip",
    `${check}<span class="tally-number"><span>${count - 1}</span><span>${count}</span></span> done today`,
  );
  // Park the counter beside the new-chat button, where the next task starts.
  const anchor = document
    .querySelector('.top-strip [aria-label="New chat"]')!
    .getBoundingClientRect();
  Object.assign(chip.style, {
    right: `${innerWidth - anchor.left + 8}px`,
    top: `${anchor.top + anchor.height / 2 - chip.offsetHeight / 2}px`,
  });
  const [x, y] = centre(from);
  const target = chip.querySelector("svg")!.getBoundingClientRect();
  const [tx, ty] = centre(target);
  const arrival = elastic ? 490 : 560;
  chip.animate(
    [
      { opacity: 0, transform: "translateY(-4px)" },
      { opacity: 1, transform: "none" },
    ],
    { duration: 200, easing: easing.out, fill: both },
  );
  chip.animate(
    elastic
      ? [
          { transform: "none", easing: easing.out },
          { offset: 0.17, transform: "translateY(3px) scale(1.06, 0.92)", easing: easing.springy },
          { transform: "none" },
        ]
      : [{ transform: "scale(1.1)" }, { transform: "none" }],
    { delay: arrival, duration: 360, easing: elastic ? "linear" : easing.springy },
  );
  for (const [index, digit] of [...chip.querySelectorAll(".tally-number > span")].entries())
    digit.animate(
      {
        transform: index ? ["translateY(100%)", "none"] : ["none", "translateY(-100%)"],
        opacity: index ? [0, 1] : [1, 0],
      },
      { delay: arrival, duration: 260, easing: easing.out, fill: both },
    );
  chip
    .querySelector("path")!
    .animate(
      { strokeDashoffset: [1, 0] },
      { delay: arrival, duration: 220, easing: easing.out, fill: both },
    );
  chip.animate({ opacity: [1, 0] }, { delay: 2200, duration: 400, fill: forwards });
  const dot = pointAt(layer, "tally-dot", x, y);
  const at = (dx: number, dy: number, scale = 1) =>
    `translate(calc(-50% + ${dx}px), calc(-50% + ${dy}px)) scale(${scale})`;
  if (elastic) {
    dot.animate(
      [
        { transform: at(0, 3, 0.4), opacity: 0 },
        { offset: 0.13, transform: at(0, 4, 1.15), opacity: 1 },
        { offset: 0.54, transform: at((tx - x) * 0.5, (ty - y) / 2 + 15), opacity: 1 },
        { offset: 0.94, transform: at(tx - x, ty - y, 0.7), opacity: 1 },
        { transform: at(tx - x, ty - y, 0.4), opacity: 0 },
      ],
      { delay: 115, duration: arrival - 115, fill: both },
    );
  } else {
    dot.animate(
      [
        { transform: at(0, 0, 0), opacity: 1 },
        { offset: 0.25, transform: at(0, 0, 1.2) },
        { offset: 0.6, transform: at((tx - x) * 0.55, (ty - y) * 0.1) },
        { transform: at(tx - x, ty - y, 0.6), opacity: 0.4 },
      ],
      { delay: 80, duration: arrival - 80, easing: easing.inOut, fill: both },
    );
  }
  return arrival;
}
