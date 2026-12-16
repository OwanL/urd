import assert from "node:assert/strict";
import { test } from "node:test";
import { observeTranscriptWarmth, Warmth } from "../../../chat/TranscriptWarmth.ts";
import { observeImage } from "../../../chat/transcript/TranscriptImageLoading.ts";
import {
  transcriptRetentionMargin,
  transcriptTargetGeometry,
  transcriptViewportGeometry,
} from "../../../chat/transcript/TranscriptGeometry.ts";

const viewportTop = 102;
const viewportHeight = 100;
const viewportBottom = viewportTop + viewportHeight;

function root() {
  return {
    clientTop: 2,
    getBoundingClientRect: () => ({ top: 100 }),
  } as HTMLElement;
}

function area(clientHeight = viewportHeight) {
  return { clientHeight } as HTMLElement;
}

function targetAt(edge: "before" | "after", distance: number) {
  const height = 10;
  const top = edge === "after" ? viewportBottom + distance : viewportTop - distance - height;
  return {
    getBoundingClientRect: () => ({ top, bottom: top + height, height }),
  } as HTMLElement;
}

function geometry(
  edge: "before" | "after",
  distance: number,
  direction: "forward" | "backward" | null,
) {
  const viewport = transcriptViewportGeometry(root(), area().clientHeight);
  assert.ok(viewport);
  return transcriptTargetGeometry(viewport, targetAt(edge, distance), direction);
}

void test("transcript and image distance bands agree at symmetric and directional leads", () => {
  assert.equal(transcriptRetentionMargin, 448);
  for (const edge of ["before", "after"] as const) {
    const againstTravel = edge === "after" ? "backward" : "forward";
    assert.deepEqual(
      [143, 144, 145].map((distance) => geometry(edge, distance, null)?.region),
      ["near", "near", "retained"],
    );
    assert.deepEqual(
      [143, 144, 145].map((distance) => geometry(edge, distance, againstTravel)?.region),
      ["near", "near", "retained"],
    );
    assert.deepEqual(
      [447, 448, 449].map((distance) => geometry(edge, distance, null)?.region),
      ["retained", "outside", "outside"],
    );
  }

  assert.deepEqual(
    [319, 320, 321].map((distance) => geometry("after", distance, "forward")?.region),
    ["near", "near", "retained"],
  );
  assert.deepEqual(
    [319, 320, 321].map((distance) => geometry("before", distance, "backward")?.region),
    ["near", "near", "retained"],
  );
});

void test("reversing direction changes the extended lead at the next measurement", () => {
  assert.equal(geometry("after", 200, "forward")?.region, "near");
  assert.equal(geometry("after", 200, "backward")?.region, "retained");
  assert.equal(geometry("before", 200, "backward")?.region, "near");
  assert.equal(geometry("before", 200, "forward")?.region, "retained");
});

void test("zero-height transcript areas defer geometry until the area is visible", () => {
  assert.equal(transcriptViewportGeometry(root(), area(0).clientHeight), null);
  const viewport = transcriptViewportGeometry(root(), area().clientHeight);
  assert.ok(viewport);
  const visible = transcriptTargetGeometry(viewport, targetAt("after", 0), null);
  assert.deepEqual(visible, { distance: 0, height: 10, region: "visible" });
});

void test("image remounts retain their own direction while warmth keeps scrolling", () => {
  const originals = [
    "HTMLElement",
    "IntersectionObserver",
    "ResizeObserver",
    "requestAnimationFrame",
    "cancelAnimationFrame",
  ].map((name) => [name, Object.getOwnPropertyDescriptor(globalThis, name)] as const);
  const frames = new Map<number, FrameRequestCallback>();
  let nextFrame = 0;

  class GeometryElement {
    scrollTop = 0;
    clientTop = 0;
    clientHeight = 100;
    parentElement: GeometryElement | null = null;
    classList = { contains: () => false };
    listeners = new Set<EventListener>();
    rect: { top: number; bottom: number; height: number };

    constructor(rect: { top: number; bottom: number; height: number }) {
      this.rect = rect;
    }

    getBoundingClientRect() {
      return this.rect as DOMRect;
    }

    addEventListener(_type: string, listener: EventListenerOrEventListenerObject) {
      this.listeners.add(listener as EventListener);
    }

    removeEventListener(_type: string, listener: EventListenerOrEventListenerObject) {
      this.listeners.delete(listener as EventListener);
    }

    emitScroll() {
      for (const listener of this.listeners) listener(new Event("scroll"));
    }
  }

  class IntersectionObserverStub {
    static instances: IntersectionObserverStub[] = [];
    private callback: IntersectionObserverCallback;

    constructor(callback: IntersectionObserverCallback) {
      this.callback = callback;
      IntersectionObserverStub.instances.push(this);
    }

    observe(_target: Element) {}
    unobserve(_target: Element) {}
    disconnect() {}

    intersect(target: Element, isIntersecting: boolean) {
      this.callback(
        [{ target, isIntersecting } as IntersectionObserverEntry],
        this as unknown as IntersectionObserver,
      );
    }
  }

  class ResizeObserverStub {
    constructor(_callback: ResizeObserverCallback) {}
    observe(_target: Element) {}
    unobserve(_target: Element) {}
    disconnect() {}
  }

  Object.defineProperty(globalThis, "HTMLElement", { value: GeometryElement, configurable: true });
  Object.defineProperty(globalThis, "IntersectionObserver", {
    value: IntersectionObserverStub,
    configurable: true,
  });
  Object.defineProperty(globalThis, "ResizeObserver", {
    value: ResizeObserverStub,
    configurable: true,
  });
  Object.defineProperty(globalThis, "requestAnimationFrame", {
    value: (callback: FrameRequestCallback) => {
      const id = ++nextFrame;
      frames.set(id, callback);
      return id;
    },
    configurable: true,
  });
  Object.defineProperty(globalThis, "cancelAnimationFrame", {
    value: (id: number) => frames.delete(id),
    configurable: true,
  });

  try {
    const root = new GeometryElement({ top: 0, bottom: 100, height: 100 });
    const target = new GeometryElement({ top: 300, bottom: 310, height: 10 });
    const warmth: number[] = [];
    const images: string[] = [];
    const stopWarmth = observeTranscriptWarmth(
      root as unknown as HTMLElement,
      target as unknown as HTMLElement,
      (priority) => warmth.push(priority),
    );
    let stopImage = observeImage(
      root as unknown as HTMLElement,
      target as unknown as HTMLElement,
      (priority) => images.push(priority),
    );
    const flushFrames = () => {
      while (frames.size) {
        const pending = [...frames.values()];
        frames.clear();
        for (const callback of pending) callback(performance.now());
      }
    };
    const notifyIntersections = (isIntersecting: boolean) => {
      for (const observer of IntersectionObserverStub.instances)
        observer.intersect(target as unknown as Element, isIntersecting);
    };

    notifyIntersections(true);
    flushFrames();
    root.scrollTop = 10;
    root.emitScroll();
    flushFrames();
    assert.equal(warmth.at(-1), Warmth.warm);
    assert.equal(images.at(-1), "near");

    const warmthCount = warmth.length;
    const imageCount = images.length;
    root.clientHeight = 0;
    root.scrollTop = 90;
    root.emitScroll();
    flushFrames();
    root.scrollTop = 10;
    root.emitScroll();
    flushFrames();
    assert.equal(warmth.length, warmthCount);
    assert.equal(images.length, imageCount);
    root.clientHeight = 100;
    root.emitScroll();
    flushFrames();
    assert.equal(warmth.at(-1), Warmth.warm);
    assert.equal(images.at(-1), "near");
    assert.ok(warmth.length > warmthCount);
    assert.ok(images.length > imageCount);

    stopImage();
    stopImage = observeImage(
      root as unknown as HTMLElement,
      target as unknown as HTMLElement,
      (priority) => images.push(priority),
    );
    notifyIntersections(true);
    root.emitScroll();
    flushFrames();
    assert.equal(warmth.at(-1), Warmth.warm);
    assert.equal(images.at(-1), "retained");

    target.rect = { top: 548, bottom: 558, height: 10 };
    notifyIntersections(false);
    root.emitScroll();
    flushFrames();
    assert.equal(warmth.at(-1), Warmth.outside);
    assert.equal(images.at(-1), "outside");

    target.rect = { top: 547, bottom: 557, height: 10 };
    notifyIntersections(true);
    root.emitScroll();
    flushFrames();
    assert.equal(warmth.at(-1), Warmth.retained);
    assert.equal(images.at(-1), "retained");

    target.rect = { top: 548, bottom: 558, height: 10 };
    notifyIntersections(false);
    root.emitScroll();
    flushFrames();
    root.scrollTop = 0;
    root.emitScroll();
    flushFrames();
    target.rect = { top: 300, bottom: 310, height: 10 };
    notifyIntersections(true);
    root.emitScroll();
    flushFrames();
    assert.equal(warmth.at(-1), Warmth.retained);
    assert.equal(images.at(-1), "retained");

    stopImage();
    stopWarmth();
  } finally {
    for (const [name, descriptor] of originals) {
      if (descriptor) Object.defineProperty(globalThis, name, descriptor);
      else Reflect.deleteProperty(globalThis, name);
    }
  }
});
