namespace Urd.Core.Execution;

// Observable phases of a model request, not measurements of hidden provider compute.
internal enum ModelWorkingPhase {
  WaitingForResponse,
  Reasoning,
  Generation,
  // The main response observer uses this for tool calls, argument deltas and non-text data.
  Unclassified,
  Compaction
}
