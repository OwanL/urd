import {
  compactionSlider,
  compactionSliderPosition,
  defaultCompactionTriggerTokenCount,
} from "../preferences/CompactionTrigger.ts";
import type { CompactionTrigger } from "../preferences/useCompactionTrigger.ts";
import { SettingsSlider } from "./SettingsSlider.tsx";

const tokenFormat = new Intl.NumberFormat();
const describeTokens = (tokens: number) => `${tokenFormat.format(tokens)} tokens`;

export function CompactionSetting({ tokens, ...controls }: CompactionTrigger) {
  return (
    <SettingsSlider
      label="Compaction trigger"
      description={`Default: ${describeTokens(defaultCompactionTriggerTokenCount)}. Smaller context windows may trigger compaction earlier.`}
      {...compactionSlider}
      position={compactionSliderPosition(tokens)}
      valueText={describeTokens(tokens)}
      describePosition={describeTokens}
      {...controls}
    />
  );
}
