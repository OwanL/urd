namespace Urd.Core.Execution;

// Observable phases of a model request, not measurements of hidden provider compute.
internal enum ModelWorkingPhase { WaitingForResponse, Reasoning, Generation, Unclassified }
