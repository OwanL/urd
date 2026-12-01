import type { UiPreferencePatch } from "./PreferencesClient.ts";

const motionKey = "urd.always-animate.v1";
const soundKey = "urd.attention-sounds.v1";

export function readLegacyUiPreferences(): { patch: UiPreferencePatch; clear(): void } | null {
  try {
    const storage = window.localStorage;
    const alwaysAnimate = storage.getItem(motionKey) === "on";
    const muted = storage.getItem(soundKey) === "off";
    if (!alwaysAnimate && !muted) return null;
    return {
      patch: {
        ...(alwaysAnimate && { alwaysAnimate: true }),
        ...(muted && { attentionSounds: false }),
      },
      clear() {
        try {
          if (alwaysAnimate && storage.getItem(motionKey) === "on") storage.removeItem(motionKey);
          if (muted && storage.getItem(soundKey) === "off") storage.removeItem(soundKey);
        } catch {
          // Import is safe to retry: existing profile choices take precedence.
        }
      },
    };
  } catch {
    return null;
  }
}
