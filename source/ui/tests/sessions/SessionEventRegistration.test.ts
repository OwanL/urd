import assert from "node:assert/strict";
import test from "node:test";
import { sessionEventStream, waitFor, flush, deferred } from "./SessionEventFixtures.ts";

void test(
  "coalesces registration updates and ignores changes after unwatching",
  { timeout: 2_000 },
  async (t) => {
    const heldRegistration = deferred<void>();
    const watchedChangeDelivered = deferred<void>();
    let activePosts = 0;
    let maxActivePosts = 0;
    const registrations: Array<{ open: string[]; watched: string[] }> = [];
    const changes: string[] = [];

    const { events, emit } = sessionEventStream(
      t,
      {
        change(session) {
          changes.push(session);
          if (session === "b") watchedChangeDelivered.resolve();
        },
      },
      async (registration) => {
        activePosts++;
        maxActivePosts = Math.max(maxActivePosts, activePosts);
        registrations.push(registration);
        try {
          if (registration.open.includes("a")) await heldRegistration.promise;
        } finally {
          activePosts--;
        }
      },
    );
    events.start();
    await waitFor(() => registrations.length === 1);
    events.update(["a"], ["a"]);
    await waitFor(() => registrations.length === 2);
    events.update(["a", "b"], ["b"]);
    events.update(["b"], ["b"]);
    emit("status", { session: "a", boot: "b", version: 1, status: "running" });
    emit("change", { session: "a", boot: "b", version: 1 });
    heldRegistration.resolve();

    await waitFor(() => registrations.length === 3);
    emit("status", { session: "b", boot: "b", version: 2, status: "running" });
    emit("change", { session: "b", boot: "b", version: 2 });
    // Delivery requires both the final registration acknowledgement and its status frame.
    await watchedChangeDelivered.promise;

    assert.deepEqual(registrations, [
      { open: [], watched: [] },
      { open: ["a"], watched: ["a"] },
      { open: ["b"], watched: ["b"] },
    ]);
    assert.deepEqual(changes, ["b"]);
    assert.equal(maxActivePosts, 1);
  },
);

void test("retains a change received before status until both handshake steps complete", async (t) => {
  const watchedRegistration = deferred<void>();
  let registrationCount = 0;
  const changes: Array<[string, string]> = [];

  const { events, emit } = sessionEventStream(
    t,
    {
      change: (session, notice) => changes.push([session, notice]),
    },
    async () => {
      registrationCount++;
      if (registrationCount > 1) await watchedRegistration.promise;
    },
  );
  events.start();
  await waitFor(() => registrationCount === 1);
  await flush();

  events.update(["a"], ["a"]);
  await waitFor(() => registrationCount === 2);
  emit("change", { session: "a", boot: "b", version: 5 });
  await flush();
  assert.deepEqual(changes, []);

  watchedRegistration.resolve();
  await flush();
  assert.deepEqual(changes, []);
  emit("status", { session: "a", boot: "b", version: 5, status: "running" });
  await waitFor(() => changes.length === 1);

  assert.deepEqual(changes, [["a", "1:b:5:2"]]);
});

void test("waits for status and registration acknowledgement before releasing changes", async (t) => {
  const firstRegistration = deferred<void>();
  const secondRegistration = deferred<void>();
  const registrations: Array<{ open: string[]; watched: string[] }> = [];
  const changes: Array<[string, string]> = [];

  const { events, emit } = sessionEventStream(
    t,
    {
      change: (session, notice) => changes.push([session, notice]),
    },
    async (registration) => {
      registrations.push(registration);
      if (registrations.length === 2) await firstRegistration.promise;
      if (registrations.length === 3) await secondRegistration.promise;
    },
  );
  events.start();
  await waitFor(() => registrations.length === 1);
  await flush();

  events.update(["a"], ["a"]);
  await waitFor(() => registrations.length === 2);

  emit("change", { session: "a", boot: "b", version: 5 });
  await flush();
  assert.deepEqual(changes, []);

  emit("status", { session: "a", boot: "b", version: 5, status: "running" });
  await flush();
  assert.deepEqual(changes, []);

  emit("change", { session: "a", boot: "b", version: 4 });
  emit("change", { session: "a", boot: "b", version: 5 });
  await flush();
  assert.deepEqual(changes, []);

  events.update(["b"], ["b"]);
  events.update(["a"], ["a"]);
  firstRegistration.resolve();
  await waitFor(() => registrations.length === 3 && changes.length === 1);
  assert.deepEqual(changes, [["a", "1:b:5:2"]]);

  emit("change", { session: "a", boot: "b", version: 5 });
  await flush();
  assert.equal(changes.length, 1);
  emit("status", { session: "a", boot: "b", version: 5, status: "running" });
  emit("change", { session: "a", boot: "b", version: 5 });
  await flush();
  assert.equal(changes.length, 1);

  secondRegistration.resolve();
  await waitFor(() => changes.length === 2);
  assert.deepEqual(changes[1], ["a", "1:b:5:3"]);
  assert.deepEqual(registrations, [
    { open: [], watched: [] },
    { open: ["a"], watched: ["a"] },
    { open: ["a"], watched: ["a"] },
  ]);
});
