import { describe } from "node:test";

void describe("directory and source pickers", { concurrency: 3 }, async () => {
  await import("./FolderPicker.cases.ts");
  await import("./SetupDirectory.cases.ts");
  await import("./SourceIgnorePicker.cases.ts");
});
