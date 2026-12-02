namespace Urd.Core.Execution;

// An execution-local call that has started and whose result recording has not yet finished.
internal sealed record ActiveToolCall(Guid RequestId, string CallId, string Name, string? Label,
    DateTimeOffset StartedAt, bool IsBackground, bool Stopping, bool CanCancel);
