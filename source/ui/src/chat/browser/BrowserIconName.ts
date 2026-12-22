import type { IconName } from "../../controls/Icon.tsx";

export type BrowserIconName = Extract<IconName, "key" | "minimize" | "maximize" | "restore">;
