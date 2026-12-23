import assert from "node:assert/strict";
import test from "node:test";
import {
  sameProviderConnection,
  type ProviderConnection,
} from "../../src/providers/ProviderConnection.ts";
import {
  credentialState,
  providerReady,
  providerSetupState,
} from "../../src/providers/ProviderConnectionStatus.ts";
import type { ProviderCredentialStatus } from "../../src/providers/ProviderCredentials.ts";

const connection: ProviderConnection = {
  id: "one",
  name: "ChatGPT",
  route: "chatGpt",
  api: "openAIResponses",
  endpoint: "https://api.openai.com/v1",
  authentication: "oAuth",
};

const credential: ProviderCredentialStatus = {
  connectionId: connection.id,
  hasCredentials: false,
  requiresSignIn: true,
  accountLabel: null,
  expiresAt: null,
  planAccessGranted: null,
  isDisconnecting: false,
};

void test("connection equality covers the full saved binding", () => {
  assert.equal(sameProviderConnection(connection, { ...connection }), true);
  assert.equal(sameProviderConnection(connection, { ...connection, id: "two" }), false);
  assert.equal(sameProviderConnection(connection, { ...connection, name: "Other" }), false);
  assert.equal(sameProviderConnection(connection, { ...connection, route: "openAI" }), false);
  assert.equal(
    sameProviderConnection(connection, { ...connection, api: "openAIChatCompletions" }),
    false,
  );
  assert.equal(
    sameProviderConnection(connection, { ...connection, endpoint: "https://other.example/v1" }),
    false,
  );
  assert.equal(
    sameProviderConnection(connection, { ...connection, authentication: "none" }),
    false,
  );
});

void test("readiness handles authentication, credential health and disconnects", () => {
  const anonymous = { ...connection, authentication: "none" } as const;
  const connected = { ...credential, hasCredentials: true, requiresSignIn: false };
  assert.equal(providerReady(connection, undefined), false);
  assert.equal(providerReady(connection, credential), false);
  assert.equal(providerReady(connection, { ...connected, requiresSignIn: true }), false);
  assert.equal(providerReady(connection, { ...connected, planAccessGranted: false }), false);
  assert.equal(providerReady(connection, { ...connected, isDisconnecting: true }), false);
  assert.equal(providerReady(connection, { ...connected, credentialsUnavailable: true }), false);
  assert.equal(
    credentialState(connection, {
      ...credential,
      credentialsUnavailable: true,
      requiresSignIn: true,
      planAccessGranted: false,
    }),
    "credentialsUnavailable",
  );
  assert.equal(
    providerSetupState(connection, { ...connected, credentialsUnavailable: true }),
    "complete",
  );
  assert.equal(providerReady(anonymous, { ...credential, credentialsUnavailable: true }), true);
  assert.equal(providerReady(connection, connected), true);
  assert.equal(providerReady(anonymous, undefined), true);
  assert.equal(providerReady(anonymous, credential), true);
  assert.equal(providerReady(anonymous, { ...credential, isDisconnecting: true }), false);
});

void test("setup membership uses saved credentials, not current provider health", () => {
  const apiKeyConnection = { ...connection, authentication: "apiKey" } as const;
  assert.equal(
    providerSetupState({ ...connection, authentication: "none" }, undefined),
    "complete",
  );
  assert.equal(providerSetupState(apiKeyConnection, undefined), "unknown");
  assert.equal(providerSetupState(apiKeyConnection, credential), "incomplete");
  assert.equal(
    providerSetupState(apiKeyConnection, {
      ...credential,
      hasCredentials: true,
      requiresSignIn: false,
      expiresAt: "2000-01-01T00:00:00Z",
      planAccessGranted: false,
      isDisconnecting: true,
    }),
    "complete",
  );
});

void test("credential summaries distinguish missing and connected credentials", () => {
  assert.equal(credentialState(connection, undefined), "unknown");
  assert.equal(credentialState(connection, credential), "noCredentials");
  assert.equal(
    credentialState(connection, { ...credential, hasCredentials: true, requiresSignIn: false }),
    "connected",
  );
});
