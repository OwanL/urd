export interface ActivityPhase {
  readonly label: string;
  readonly startedAt?: string | null;
  readonly retryAt?: string | null;
}

export interface ActivityCall {
  readonly requestId: string;
  readonly callId: string;
  readonly name: string;
  readonly label?: string | null;
  readonly startedAt: string;
  readonly isBackground: boolean;
  readonly stopping: boolean;
  readonly canCancel?: boolean;
  readonly agent: ActivityNode | null;
}

export interface ActivityNode {
  readonly sessionId: string;
  readonly executionId: string;
  readonly phase: ActivityPhase | null;
  readonly calls: readonly ActivityCall[];
  readonly title?: string | null;
  readonly additionalCount?: number;
}

export interface ActivityCallTarget {
  readonly rootExecutionId: string;
  readonly sessionId: string;
  readonly executionId: string;
  readonly requestId: string;
  readonly callId: string;
}
