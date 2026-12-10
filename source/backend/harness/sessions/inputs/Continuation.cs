using System.Text.Json.Serialization;
using Urd.Core.Providers;

namespace Urd.Core.Sessions;

// Immutable command to continue model context or resume a specific interrupt checkpoint.
public sealed record ContinuationSubmission(
    Guid OperationId, long ExpectedHistoryRevision, Guid ExpectedLastExecutionId, LlmSelection? LlmSelection,
    [property: JsonRequired] bool ResumePaused, Guid? ExpectedInterruptId = null);

// Durable acknowledgement of acceptance, not proof that a resumed driver started.
public sealed record ContinuationReceipt(Guid SessionId, Guid OperationId, Guid ExecutionId);
