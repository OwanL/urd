using Microsoft.Extensions.AI;
using Urd.Core.Context;
using Urd.Core.Storage;
using Urd.Core.Providers;
using Urd.Core.Preferences;
using Urd.Core.Tools;

namespace Urd.Core.Sessions;

// A bounded child session owned by one parent tool call. It runs a single assignment to a final
// report; the owning parent call admits its inputs, so user messages are never accepted here.
public sealed class SubagentSession : SessionBase {
  internal Guid ParentSessionId { get; }
  internal string OwningCallId { get; }
  internal Guid? OwningRequestId { get; }
  internal Guid ParentExecutionId { get; set; } // Set before live registration, under the registry lock.
  internal ModelBucket Bucket { get; }

  internal SubagentSession(SessionRecord record, UrdStore store, Func<ProviderConnection, IChatClient> createChatClient)
      : this(record, store, LlmModel.Borrow(createChatClient), ModelBucket.Small) { }

  internal SubagentSession(SessionRecord record, UrdStore store, Func<LlmSelection, LlmModel> getModel,
      ModelBucket bucket, ToolCatalog? tools = null, IChatProcesses? processes = null, PendingToolCalls? pending = null,
      PreferenceManager? preferences = null, ModelSelector? modelSelector = null, ISubagentRunner? subagents = null,
      int depth = 1)
      : base(record, SessionKind.Subagent, store, getModel, tools, processes, pending, preferences,
          modelSelector, subagents, depth, bucket) {
    if (record.Kind != SessionKind.Subagent || record.ParentSessionId is null || record.OwningCallId is null)
      throw new ArgumentException("Subagent records require a parent session and an owning call.", nameof(record));
    ParentSessionId = record.ParentSessionId.Value;
    OwningCallId = record.OwningCallId;
    OwningRequestId = record.OwningRequestId;
    Bucket = bucket;
  }

  // Inherited context is quoted parent data. Only the final prompt is the task.
  internal override string SelectTitlePrompt(string[] prompts) => prompts[^1];

  internal async Task<SubagentCall> WithLiveCallStateAsync(StoredSubagentCall stored, CancellationToken cancellation) {
    using var held = await LockAsync(cancellation);
    if (!CanStartWork || IsInterrupted || HistoryRevision != stored.HistoryRevision
        || CurrentExecution is not { IsStopping: false } execution || execution.ExecutionId != stored.ActiveExecutionId)
      return stored.Call;

    var backgroundTools = execution.IsParkedOnBackgroundTools ? execution.ReadBackgroundTools() : null;
    return stored.Call with {
      ContextUsage = execution is { IsCompacting: false, ContextEstimate.UsedTokens: long tokens }
          ? new(tokens, SessionContextUsageSource.Estimated) : stored.Call.ContextUsage,
      WaitingForBackgroundTools = backgroundTools is not null,
      BackgroundTools = backgroundTools,
      Activity = execution.ReadSubagentActivity(),
      PhaseLabel = execution.Activity.Read()?.Label
    };
  }

  // The inherited quote opens the assignment; the task follows as its own input.
  internal Task<Guid> StartAssignmentAsync(string task, SubagentContextInput? context, LlmSelection selection) {
    ArgumentException.ThrowIfNullOrWhiteSpace(task);
    selection.Validate();
    return AdmitAssignmentAsync(task, context, selection, ParentSessionId);
  }

  // A child starts from its parent's active selection and keeps its own after compaction.
  internal override StartingContext? ReadInheritedSelection() =>
      ReadStartingContext() ?? ReadActiveStartingContext(ParentSessionId);
}
