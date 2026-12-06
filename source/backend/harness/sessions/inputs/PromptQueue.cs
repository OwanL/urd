namespace Urd.Core.Sessions;

public sealed record PromptQueueView(Guid SessionId, IReadOnlyList<QueuedPrompt> Entries, bool Held);

public sealed record QueuedPrompt(UserMessageSubmission Submission);

public sealed record PromptQueueReceipt(Guid SessionId, UserMessageSubmission Submission, PromptQueueStatus Status);

public enum PromptQueueStatus { Queued, Dispatched, Removed }
