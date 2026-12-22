import type { BrowserContext, Locator } from "playwright";
import type { UiPreferencePatch, UiPreferences } from "../../src/preferences/PreferencesClient.ts";

export const focused = (locator: Locator) =>
  locator.evaluate((element) => element === document.activeElement);

export async function mockPreferences(context: BrowserContext) {
  let ui: UiPreferences = { alwaysAnimate: null, attentionSounds: null };
  const state = { nextFailure: null as Promise<void> | null };
  await context.route("**/api/preferences**", async (route) => {
    if (route.request().method() === "POST") {
      const failure = state.nextFailure;
      state.nextFailure = null;
      if (failure) {
        await failure;
        return route.fulfill({ status: 503 });
      }
      const patch = route.request().postDataJSON() as UiPreferencePatch;
      ui = { ...ui, ...patch };
    }
    await route.fulfill({ json: { ui } });
  });
  return state;
}
