import assert from "node:assert/strict";
import test from "node:test";
import { sessionEventStream, waitFor, deferred } from "./SessionEventFixtures.ts";

void test("serialises registration posts and coalesces updates to the latest watch", async (t) => {
  const connected = deferred<void>();
  const heldRegistration = deferred<void>();
  const registrations: Array<{ open: string[]; watched: string[] }> = [];
  const acknowledged: (readonly string[])[] = [];
  const statuses: string[] = [];
  const { events, emit } = sessionEventStream(
    t,
    {
      connected: () => connected.resolve(),
      registered: (_stream, open) => acknowledged.push(open),
      status: (session) => statuses.push(session),
    },
    async (registration) => {
      registrations.push(registration);
      if (registration.open.includes("a")) await heldRegistration.promise;
    },
  );
  events.start();
  await connected.promise;
  assert.deepEqual(registrations, [], "a new stream already has no subscriptions");
  events.update(["a"], ["a"]);
  await waitFor(() => registrations.length === 1);
  events.update(["a", "b"], ["b"]);
  events.update(["b"], ["b"]);
  emit("status", { session: "a", boot: "b", version: 1, status: "running" });
  emit("status", { session: "b", boot: "b", version: 2, status: "running" });
  await waitFor(() => statuses.includes("b"));
  assert.deepEqual(statuses, ["b"]);
  assert.equal(registrations.length, 1);
  assert.deepEqual(acknowledged, []);

  heldRegistration.resolve();
  await waitFor(() => acknowledged.length === 2);
  events.update([], []);
  await waitFor(() => acknowledged.length === 3);
  assert.deepEqual(registrations, [
    { open: ["a"], watched: ["a"] },
    { open: ["b"], watched: ["b"] },
    { open: [], watched: [] },
  ]);
  assert.deepEqual(acknowledged, [["a"], ["b"], []]);
});

void test("reposts a watch restored while its first registration is in flight", async (t) => {
  const firstRegistration = deferred<void>();
  const registrations: Array<{ open: string[]; watched: string[] }> = [];
  let acknowledgements = 0;
  const { events } = sessionEventStream(
    t,
    {
      registered() {
        acknowledgements++;
      },
    },
    async (registration) => {
      registrations.push(registration);
      if (registrations.length === 1) await firstRegistration.promise;
    },
  );
  events.update(["a"], ["a"]);
  events.start();
  await waitFor(() => registrations.length === 1);
  events.update(["b"], ["b"]);
  events.update(["a"], ["a"]);
  firstRegistration.resolve();
  await waitFor(() => acknowledgements === 2);
  assert.deepEqual(registrations, [
    { open: ["a"], watched: ["a"] },
    { open: ["a"], watched: ["a"] },
  ]);
});
