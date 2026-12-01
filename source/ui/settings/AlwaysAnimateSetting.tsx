import { setAlwaysAnimate, useAlwaysAnimate } from "../preferences/MotionPreference.ts";

export function AlwaysAnimateSetting() {
  const enabled = useAlwaysAnimate();
  return (
    <label class="general-settings-checkbox">
      <input
        type="checkbox"
        checked={enabled}
        onChange={(event) => setAlwaysAnimate(event.currentTarget.checked)}
      />
      Always animate
    </label>
  );
}
