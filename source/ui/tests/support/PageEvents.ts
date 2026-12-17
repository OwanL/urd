import type { TestContext } from "node:test";

export function stubPageEvents(t: TestContext) {
  for (const [key, value] of Object.entries({
    window: Object.assign(new EventTarget(), { clearTimeout }),
    document: new EventTarget(),
    HTMLElement: class {},
  })) {
    const old = Object.getOwnPropertyDescriptor(globalThis, key);
    Object.defineProperty(globalThis, key, { configurable: true, value });
    t.after(() => {
      if (old) Object.defineProperty(globalThis, key, old);
      else Reflect.deleteProperty(globalThis, key);
    });
  }
}
