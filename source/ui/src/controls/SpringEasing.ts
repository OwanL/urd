/**
 * A damped spring as a CSS `linear()` easing that settles within the animation's duration.
 * `damping` is the damping ratio: lower values overshoot more.
 */
export function springEasing(damping: number): string {
  const samples = 40;
  const decay = Math.log(1000); // The envelope reaches 0.1% at the end of the duration.
  const omega = decay / damping;
  const damped = omega * Math.sqrt(1 - damping * damping);
  const points = Array.from({ length: samples + 1 }, (_, index) => {
    const t = index / samples;
    const value =
      1 -
      Math.exp(-decay * t) *
        (Math.cos(damped * t) + ((damping * omega) / damped) * Math.sin(damped * t));
    return index === samples ? 1 : Math.round(value * 1000) / 1000;
  });
  return `linear(${points.join(", ")})`;
}
