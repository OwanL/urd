import { describe } from "node:test";

void describe("provider interactions", { concurrency: true }, async () => {
  await import("./ModelPicker.cases.ts");
  await import("./ProfileSecrets.cases.ts");
  await import("./ProviderCatalog.cases.ts");
  await import("./RemovedProvider.cases.ts");
});
