import { useCallback } from "preact/hooks";
import type { PreferencesState } from "../preferences/usePreferences.ts";
import { useSliderPreference } from "../preferences/useSliderPreference.ts";
import { SettingsSlider } from "./SettingsSlider.tsx";

const maxFiniteStop = 8;
const unlimitedStop = maxFiniteStop + 1;
// The server uses a nonnegative Int32 limit. Int32.MaxValue has no practical limit.
const unlimitedDepth = 2_147_483_647;

function describeDepth(depth: number): string {
  if (depth === 0) return "Off";
  if (depth === unlimitedDepth) return "Unlimited";
  return String(depth);
}

const depthAt = (stop: number) => (stop === unlimitedStop ? unlimitedDepth : stop);
const describeStop = (stop: number) => describeDepth(depthAt(stop));

export function useMaxSubagentDepth(state: PreferencesState) {
  return useSliderPreference(
    state,
    "maxSubagentDepth",
    state.preferences?.maxSubagentDepth,
    state.saveMaxSubagentDepth,
    (depth) => depth,
  );
}

export function MaxSubagentDepth({
  value,
  commit,
  ...controls
}: ReturnType<typeof useMaxSubagentDepth>) {
  const select = useCallback((stop: number) => commit(depthAt(stop)), [commit]);
  return (
    <SettingsSlider
      label="Max subagent depth"
      min={0}
      max={unlimitedStop}
      step={1}
      position={value === unlimitedDepth ? unlimitedStop : Math.min(value ?? 0, maxFiniteStop)}
      valueText={value === null ? "—" : describeDepth(value)}
      describePosition={describeStop}
      description="Off disables delegation. The main agent is not counted."
      commit={select}
      {...controls}
    />
  );
}
