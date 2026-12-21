using Microsoft.Extensions.AI;
using Urd.Core.Compaction;
using Urd.Core.Execution;
using Urd.Core.Preferences;
using Urd.Core.Providers;
using Urd.Core.Sessions;
using Urd.Core.Tools;

namespace Urd.Core.Context;

// One per execution. Only the starting snapshot survives between requests; history comes from storage.
internal sealed class SessionContextManager(SessionBase session, SessionExecutionRecorder recorder,
    LlmSelection selection, StartingContextBuilder builder, ToolCatalog toolCatalog,
    PendingToolCalls pending, SessionActivityPhase activity, CancellationToken stop) {
  private StartingContext? startingContext;
  private Guid? automaticBoundary;

  private StartingContextInput ContextInput() => new(session.Kind, selection.Family, session.WorkingDirectory,
      IncludeAllSkills: session is SubagentSession { Bucket: ModelBucket.Small or ModelBucket.Medium });

  private StartingContext? RestoreContext(StartingContext? saved) => saved is null ? null
      : saved with { Tools = toolCatalog.Restore(saved.Tools, selection.Family) };

  private static Guid BoundaryOf(LlmRequest request) => request.Context?.PreviousCompaction?.Id ?? Guid.Empty;

  internal StartingContext? ReuseOrRestore(LlmRequest request) {
    Guid boundary = BoundaryOf(request);
    if (startingContext?.BoundaryId != boundary)
      startingContext = RestoreContext(session.ReadStartingContext(boundary));
    return startingContext;
  }

  internal readonly record struct Preparation(Guid Boundary, string TaskInput, string[] NewMessages, UserPreferences Preferences);

  internal Preparation PlanStartingContext(LlmRequest request) {
    Guid boundary = BoundaryOf(request);
    UserPreferences captured = session.ReadPreferences();
    string[] newMessages = request.Context is { } history
        ? history.Messages.Where(message => message.Location.RequestId == request.RequestId && message.StartsUserTurn)
            .Select(message => PrepassPrompt(message.Message)).ToArray()
        : request.Messages.Where(message => message.Role == ChatRole.User).Select(PrepassPrompt).ToArray();
    string task = boundary == Guid.Empty ? string.Join("\n\n", newMessages)
        : request.Context!.PreviousCompaction!.Summary;
    if (boundary != Guid.Empty && automaticBoundary != boundary && newMessages.Length > 0)
      task += "\n\n" + string.Join("\n\n", newMessages);

    return new(boundary, task, newMessages, captured);
  }

  internal async Task<StartingContext> PrepareAsync(Preparation plan, SessionLoop auxiliary, bool recovering) {
    Guid boundary = plan.Boundary;
    // A cold resume reuses saved context, or falls back without replaying auxiliary tool effects.
    StartingResourcePruner? pruner = recovering ? null : new(auxiliary,
        (purpose, cancellation) => ResolvePrepassModelAsync(purpose, plan.Preferences, cancellation),
        (status, candidates, resultIds) => SavePruningProgressAsync(boundary, status, candidates, resultIds), plan.TaskInput);
    HashSet<string> protectedTools = boundary == Guid.Empty ? []
        : pending.List().Select(call => call.Name).ToHashSet(StringComparer.Ordinal);
    activity.SetPhase("Preparing context");
    startingContext = await builder.PrepareAsync(ContextInput(), boundary,
        plan.Preferences, protectedTools, pruner, stop, session.ReadInheritedSelection());
    activity.SetPhase("Preparing request");
    stop.ThrowIfCancellationRequested();
    return startingContext;
  }

  private static string PrepassPrompt(ChatMessage message) => string.IsNullOrWhiteSpace(message.Text)
      && message.Contents.Any(content => content is DataContent) ? "Image attachment" : message.Text;

  private async Task SavePruningProgressAsync(Guid boundary, StartingResourcePruningStatus status,
      IReadOnlyList<PrepassResource> candidates, IReadOnlyList<string>? resultIds) {
    try {
      if (await recorder.RecordPruningProgressAsync(boundary, status, candidates, resultIds))
        return;
      stop.ThrowIfCancellationRequested();
      throw new AuxiliaryExecutionException("The pruning detail no longer accepts this execution.");
    } catch (OperationCanceledException) when (stop.IsCancellationRequested) {
      throw;
    } catch (Exception failure) {
      await recorder.ReportAuxiliaryFailureAsync(failure);
      throw new AuxiliaryExecutionException("Saving pruning details failed.", failure);
    }
  }

  // Missing or unavailable choices use the caller's non-model fallback, never the chat model.
  internal async Task<AuxiliaryModelResolution> ResolvePrepassModelAsync(AuxiliaryModelPurpose purpose,
      UserPreferences captured, CancellationToken cancellation) =>
      new(await session.ResolveAuxiliaryModelAsync(purpose, captured, cancellation), false);

  internal async Task<HistoryCompactionPlan?> CreateCompactionPlanAsync(Guid? requestId, CompactionReason reason,
      string? focus, ModelHistory? currentHistory) {
    stop.ThrowIfCancellationRequested();
    UserPreferences preferences = session.ReadPreferences();
    ModelHistory history = currentHistory ?? await recorder.ReadModelHistoryAsync(requestId, stop);
    // Planning may use the active snapshot or an unpruned estimate. Neither activates a boundary.
    StartingContext currentContext = startingContext ?? RestoreContext(session.ReadStartingContext())
        ?? builder.Create(ContextInput(), stop);
    HistoryCompactionPlan? plan = HistoryCompactor.CreatePlan(history, selection, currentContext, reason, focus,
        preferences.CompactionTriggerTokenCount);
    return plan is null ? null : plan with {
      BackgroundToolCalls = await recorder.ReadCompactionBackgroundCallsAsync(plan.FirstRetainedMessage.Location)
    };
  }

  internal async Task<LlmRequest> ReadCompactedRequestAsync(Guid? requestId, CompactionReason reason, ContextStamp? stamp) {
    ModelHistory compactedHistory = await recorder.ReadModelHistoryAsync(requestId, stop);
    if (reason != CompactionReason.Manual)
      automaticBoundary = compactedHistory.PreviousCompaction?.Id;
    // The claim survives compaction; only the effective boundary moves.
    return new(requestId ?? Guid.Empty, compactedHistory.ReadMessages(), compactedHistory,
        stamp is null ? null : stamp with { CompactionId = compactedHistory.PreviousCompaction?.Id });
  }
}
