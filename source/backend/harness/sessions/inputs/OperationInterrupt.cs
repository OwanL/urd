using System.Text.Json.Serialization;

namespace Urd.Core.Sessions;

// An input or continuation can be addressed before its execution identity is published.
internal enum SessionOperationKind { Message = 0, Continuation = 1, Prompt = 2, QueueResume = 3 }

internal readonly record struct SessionOperation(SessionOperationKind Kind, Guid Id);

// Requested acknowledges durable intent, not ownership drain. Only an execution interrupt names a run.
internal sealed record OperationInterruptReceipt(Guid OperationId, OperationInterruptStatus Status,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? ExecutionId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? InterruptId = null);

internal enum OperationInterruptStatus { Prevented = 0, Requested = 1, Stale = 2 }

// Queue-only Resume releases one explicitly held queue, independent of run recovery.
internal sealed record PromptQueueResumeReceipt(Guid OperationId, Guid InterruptId, PromptQueueResumeStatus Status);

internal enum PromptQueueResumeStatus { Released = 0, Stale = 1 }

internal sealed class OperationInterruptUnavailableException() : InvalidOperationException("The addressed work cannot be interrupted.");
