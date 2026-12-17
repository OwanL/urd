import assert from "node:assert/strict";
import { test } from "node:test";
import {
  observeTranscriptWarmth,
  refreshTranscriptWarmth,
  Warmth,
} from "../../../chat/TranscriptWarmth.ts";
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
  const viewport = transcriptViewportGeometry(root(), viewportHeight);
  return transcriptTargetGeometry(viewport, targetAt(edge, distance), direction);
}

void test("transcript and image distance bands agree at symmetric and directional leads", () => {
  assert.equal(transcriptRetentionMargin, 448);
  for (const edge of ["before", "after"] as const) {
    const againstTravel = edge === "after" ? "backward" : "forward";
    assert.deepEqual(
      [143, 144, 145].map((distance) => geometry(edge, distance, null).region),
      ["near", "near", "retained"],
    );
    assert.deepEqual(
      [143, 144, 145].map((distance) => geometry(edge, distance, againstTravel).region),
      ["near", "near", "retained"],
    );
    assert.deepEqual(
      [447, 448, 449].map((distance) => geometry(edge, distance, null).region),
      ["retained", "outside", "outside"],
    );
  }

  assert.deepEqual(
    [319, 320, 321].map((distance) => geometry("after", distance, "forward").region),
    ["near", "near", "retained"],
  );
  assert.deepEqual(
    [319, 320, 321].map((distance) => geometry("before", distance, "backward").region),
    ["near", "near", "retained"],
  );
});

void test("reversing direction changes the extended lead at the next measurement", () => {
  assert.equal(geometry("after", 200, "forward").region, "near");
  assert.equal(geometry("after", 200, "backward").region, "retained");
  assert.equal(geometry("before", 200, "backward").region, "near");
  assert.equal(geometry("before", 200, "forward").region, "retained");
});

void test("the visible area starts inside the scrollport border and includes touching targets", () => {
  const viewport = transcriptViewportGeometry(root(), viewportHeight);
  assert.deepEqual(viewport, { top: viewportTop, bottom: viewportBottom });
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
    private targets = new Set<Element>();
    disconnected = false;

    constructor(callback: IntersectionObserverCallback) {
      this.callback = callback;
      IntersectionObserverStub.instances.push(this);
    }

    observe(target: Element) {
      this.targets.add(target);
    }

    unobserve(target: Element) {
      this.targets.delete(target);
    }

    disconnect() {
      this.disconnected = true;
      this.targets.clear();
    }

    intersect(target: Element, isIntersecting: boolean) {
      if (this.disconnected || !this.targets.has(target)) return;
      this.callback(
        [{ target, isIntersecting } as IntersectionObserverEntry],
        this as unknown as IntersectionObserver,
      );
    }
  }

  class ResizeObserverStub {
    static instances: ResizeObserverStub[] = [];
    private targets = new Set<Element>();
    disconnected = false;

    constructor(_callback: ResizeObserverCallback) {
      ResizeObserverStub.instances.push(this);
    }

    observe(target: Element) {
      this.targets.add(target);
    }

    unobserve(target: Element) {
      this.targets.delete(target);
    }

    disconnect() {
      this.disconnected = true;
      this.targets.clear();
    }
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
    const stopFirstImage = stopImage;
    const firstImageIntersection = IntersectionObserverStub.instances.at(-1)!;
    const firstImageResize = ResizeObserverStub.instances.at(-1)!;
    assert.equal(root.listeners.size, 2);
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
    assert.equal(firstImageIntersection.disconnected, true);
    assert.equal(firstImageResize.disconnected, true);
    assert.equal(root.listeners.size, 1);
    stopImage = observeImage(
      root as unknown as HTMLElement,
      target as unknown as HTMLElement,
      (priority) => images.push(priority),
    );
    const remountedImageIntersection = IntersectionObserverStub.instances.at(-1)!;
    const intersectionCount = IntersectionObserverStub.instances.length;
    stopFirstImage();
    const otherTarget = new GeometryElement({ top: 500, bottom: 510, height: 10 });
    const stopOtherImage = observeImage(
      root as unknown as HTMLElement,
      otherTarget as unknown as HTMLElement,
      () => {},
    );
    assert.equal(
      IntersectionObserverStub.instances.length,
      intersectionCount,
      "a stale cleanup must not discard the remounted image registry",
    );
    stopOtherImage();
    assert.equal(root.listeners.size, 2);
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

    target.rect = { top: 548, bottom: 558, height: 10 };
    notifyIntersections(false);
    root.emitScroll();
    flushFrames();
    assert.equal(warmth.at(-1), Warmth.outside);
    root.clientHeight = 0;
    root.emitScroll();
    flushFrames();
    target.rect = { top: 150, bottom: 160, height: 10 };
    const warmthCountBeforeRefresh = warmth.length;
    refreshTranscriptWarmth(root as unknown as HTMLElement, target as unknown as HTMLElement);
    flushFrames();
    assert.equal(warmth.length, warmthCountBeforeRefresh);
    root.clientHeight = 100;
    root.emitScroll();
    flushFrames();
    assert.equal(warmth.at(-1), Warmth.warm);

    root.emitScroll();
    assert.equal(frames.size, 2);
    stopImage();
    assert.equal(frames.size, 1);
    assert.equal(remountedImageIntersection.disconnected, true);
    assert.equal(root.listeners.size, 1);
    stopWarmth();
    assert.equal(frames.size, 0);
    assert.equal(root.listeners.size, 0);
    const afterTeardown = IntersectionObserverStub.instances.length;
    const stopAfterTeardown = observeImage(
      root as unknown as HTMLElement,
      target as unknown as HTMLElement,
      () => {},
    );
    assert.equal(IntersectionObserverStub.instances.length, afterTeardown + 1);
    assert.equal(root.listeners.size, 1);
    stopAfterTeardown();
    assert.equal(root.listeners.size, 0);
  } finally {
    for (const [name, descriptor] of originals) {
      if (descriptor) Object.defineProperty(globalThis, name, descriptor);
      else Reflect.deleteProperty(globalThis, name);
    }
  }
});
