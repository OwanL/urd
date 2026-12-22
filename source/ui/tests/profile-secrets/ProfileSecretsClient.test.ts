import assert from "node:assert/strict";
import test from "node:test";
import { ProfileSecretsClient } from "../../src/profile-secrets/ProfileSecretsClient.ts";
import { RequestError } from "../../src/http/RequestError.ts";
import { startHttpServer } from "../support/HttpTestServer.ts";

void test("profile secret requests use the supplied origin and browser transport", async (t) => {
  const status = { state: "initializing", message: null };
  const server = await startHttpServer((_request, response) => {
    response.writeHead(200, { "content-type": "application/json" });
    response.end(JSON.stringify(status));
  });
  t.after(() => server.close());
  const client = new ProfileSecretsClient(new URL("/ignored", server.origin));
  assert.deepEqual(await client.get(), status);
  assert.deepEqual(await client.retry(), status);
  assert.deepEqual(
    server.requests.map(({ method, url, body }) => ({ method, url, body })),
    [
      { method: "GET", url: "/api/profile-secrets", body: "" },
      { method: "POST", url: "/api/profile-secrets/retry", body: "{}" },
    ],
  );
  for (const request of server.requests) {
    assert.equal(request.headers["x-urd-client"], "browser");
    assert.equal(request.headers.cookie, undefined);
  }
});

void test("denied status preserves HTTP status without retrying", async (t) => {
  const server = await startHttpServer((_request, response) => {
    response.writeHead(403).end();
  });
  t.after(() => server.close());
  await assert.rejects(new ProfileSecretsClient(server.origin).get(), (error) => {
    assert.ok(error instanceof RequestError);
    assert.equal(error.status, 403);
    return true;
  });
  assert.equal(server.requests.length, 1);
});
