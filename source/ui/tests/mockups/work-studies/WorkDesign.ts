import type { Turn } from "../session-fold/Scenario.ts";

export interface WorkDesignProps {
  turn: Turn;
  sessionId: string;
  root: HTMLElement | null;
  paused: boolean;
  open: boolean;
  onToggle: (button: HTMLButtonElement) => void;
}
