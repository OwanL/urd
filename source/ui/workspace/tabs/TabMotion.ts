import { springEasing } from "../../controls/SpringEasing.ts";

const tabTravel = { duration: 300, easing: springEasing(0.72) };
const reorderDuration = 140;
const boundedEasing = "cubic-bezier(0.15, 0.8, 0.2, 1)";
const landingSpring = springEasing(0.48);
const landingCompression = 0.82;
const gapCompression = 0.89;

type Motion = { frames: Keyframe[]; timing: KeyframeAnimationOptions };

export function tabLanding(): Motion {
  return {
    frames: [
      { scale: "1", easing: "ease-out" },
      { offset: 0.2, scale: `1 ${landingCompression}`, easing: landingSpring },
      { scale: "1" },
    ],
    timing: { duration: 210 },
  };
}

export function tabSettle(
  offset: number,
  { accent = false, reorder = false, edgeScale = 1, bounded = false, fade = false, delay = 0 } = {},
): Motion {
  const height = accent ? landingCompression : gapCompression;
  if (reorder) {
    const layer = accent ? { zIndex: "1" } : {};
    const startHeight = edgeScale < 1 ? 1 : height;
    // Reserve room for the overshoot so width and travel never enlarge the scroll area.
    const remaining = 0.18;
    return {
      frames: [
        {
          translate: `${offset}px`,
          scale: `${edgeScale} ${startHeight}`,
          easing: landingSpring,
          ...layer,
        },
        {
          offset: 0.75,
          translate: `${offset * remaining}px`,
          scale: `${1 - (1 - edgeScale) * remaining} ${1 - (1 - startHeight) * remaining}`,
          easing: "ease-out",
          ...layer,
        },
        { translate: "0px", scale: "1", ...layer },
      ],
      timing: { duration: reorderDuration, delay, fill: "backwards" },
    };
  }
  return {
    frames: [
      {
        translate: `${offset}px`,
        scale: `${edgeScale} ${height}`,
        ...(fade && { opacity: 0.4 }),
      },
      { translate: "0px", scale: "1", ...(fade && { opacity: 1 }) },
    ],
    timing: {
      ...tabTravel,
      easing: bounded ? boundedEasing : tabTravel.easing,
      delay,
      fill: "backwards",
    },
  };
}

export function tabDeparture(optimistic: boolean, toLauncher?: number): Motion {
  if (toLauncher !== undefined) {
    return {
      frames: [
        { transform: "none", opacity: 1, easing: "ease-out" },
        { offset: 0.24, transform: "translateY(1px) scale(0.98, 0.89)", opacity: 1 },
        { transform: `translateX(${toLauncher}px) scale(0.45, 0.75)`, opacity: 0 },
      ],
      timing: { duration: 205, easing: "ease-in-out", fill: "forwards" },
    };
  }
  return optimistic
    ? {
        // A press acknowledges the request, not a successful deletion.
        frames: [
          { transform: "none", opacity: 1, easing: "ease-out" },
          { offset: 0.32, transform: "translateY(2px) scale(0.98, 0.78)", opacity: 1 },
          { offset: 0.6, transform: "scale(0.89, 1.04)", opacity: 0.82 },
          { transform: "translateY(3px) scale(0.67, 0.68)", opacity: 0 },
        ],
        timing: { duration: 155, fill: "forwards" },
      }
    : {
        frames: [
          { transform: "none", opacity: 1 },
          { transform: "translateY(2px) scale(0.96, 0.9)", opacity: 0 },
        ],
        timing: { duration: 120, easing: "ease-out", fill: "forwards" },
      };
}
