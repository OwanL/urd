using Microsoft.Extensions.AI;
using Urd.Core.Providers;
using Urd.Core.Usage;

namespace Urd.Core.Execution;

// Runs and closes one model's streamed response; request preparation stays with its owner.
internal static class LlmResponseRunner {
  internal sealed class BackgroundResultReadyException : OperationCanceledException;

  internal sealed record Result(
      Exception? Failure,
      bool OutputObserved,
      IReadOnlyList<LlmToolCall> ToolCalls,
      LlmProviderResponse? ProviderResponse,
      UsageDetails? Usage,
      ProviderResponseWarning? ResponseWarning);

  internal static async Task<Result> RunAsync(LlmModel model,
      IReadOnlyList<ChatMessage> messages, ChatOptions options, Guid requestId,
      Func<LlmResponseChunk, Task> saveChunkAsync,
      Func<string, string?, Task> recordToolCallAsync, Func<Task> retractPartialResponseAsync,
      CancellationToken cancellation, Func<LlmResponseChunk, Task>? saveReasoningAsync = null,
      RequestContextEstimate? contextEstimate = null, SessionWorkingTimer? timing = null,
      SessionActivityPhase? activity = null, SubagentActivity? subagentActivity = null,
      Task? backgroundReady = null) {
    using var requestStop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
    var writer = new LlmResponseWriter(requestId, saveChunkAsync, recordToolCallAsync);
    // Reasoning preview reuses the same bounded writer; its text runs are never tool-call
    // reservations, so the second writer keeps its own tool-call identity unused.
    LlmResponseWriter? reasoningWriter = saveReasoningAsync is null ? null
        : new(requestId, saveReasoningAsync, (_, _) => Task.CompletedTask);
    var response = new LlmResponseAccumulator(writer, reasoningWriter, retractPartialResponseAsync);
    options.AdditionalProperties ??= new();
    options.AdditionalProperties[ProviderRequests.RetractPartialResponseProperty] = true;
    if (backgroundReady is not null)
      options.AdditionalProperties[ProviderRequests.NotifyAttemptStartProperty] = true;
    (Exception? failure, bool outputObserved) = await StreamAsync(
        model, messages, options, requestStop, writer, reasoningWriter, response, contextEstimate, timing, activity, subagentActivity,
        backgroundReady, cancellation);
    if (failure is ProviderOperationException && !cancellation.IsCancellationRequested) {
      try {
        await writer.FlushAsync();
        if (reasoningWriter is not null)
          await reasoningWriter.FlushAsync();
      } catch (Exception saveFailure) { failure = saveFailure; }
    }

    return new(failure, outputObserved, response.ToolCalls, response.ProviderResponse, response.Usage,
        failure is null ? response.ResponseWarning : null);
  }

  private static async Task<(Exception? Failure, bool OutputObserved)> StreamAsync(LlmModel model,
      IReadOnlyList<ChatMessage> messages, ChatOptions options, CancellationTokenSource requestStop,
      LlmResponseWriter writer, LlmResponseWriter? reasoningWriter, LlmResponseAccumulator response,
      RequestContextEstimate? contextEstimate, SessionWorkingTimer? timing, SessionActivityPhase? activity,
      SubagentActivity? subagentActivity, Task? backgroundReady, CancellationToken cancellation) {
    IAsyncEnumerator<ChatResponseUpdate>? updates = null;
    Task<bool>? pendingRead = null;
    Exception? failure = null;
    bool outputObserved = false;
    try {
      cancellation.ThrowIfCancellationRequested();
      // Compaction or context preparation can outlast the entire grace period.
      // Do not start a stale provider request just to cancel it on the first read.
      if (backgroundReady?.IsCompletedSuccessfully == true)
        throw new BackgroundResultReadyException();
      SetModelPhase(ModelWorkingPhase.WaitingForResponse);
      updates = model.StreamAsync(messages, options, requestStop.Token)
          .GetAsyncEnumerator(requestStop.Token);

      // Only race the first read of each attempt. Even a draft owns the turn
      // until its response has been successfully retracted.
      bool firstRead = true;
      while (true) {
        pendingRead = updates.MoveNextAsync().AsTask();
        if (firstRead && backgroundReady is not null && !pendingRead.IsCompleted &&
            await Task.WhenAny(pendingRead, backgroundReady) == backgroundReady &&
            backgroundReady.IsCompletedSuccessfully && activity?.WaitingForResponse == true &&
            !cancellation.IsCancellationRequested && !pendingRead.IsCompleted)
          throw new BackgroundResultReadyException();
        if (!await WaitForUpdateAndFlushAsync(writer, reasoningWriter, pendingRead, contextEstimate, cancellation))
          break;
        pendingRead = null;
        cancellation.ThrowIfCancellationRequested();
        ChatResponseUpdate update = updates.Current;
        firstRead = ProviderRequests.IsAttemptStart(update);
        if (firstRead) {
          // The grace period may have elapsed while the provider was paused or waiting to retry.
          if (backgroundReady?.IsCompletedSuccessfully == true && activity?.WaitingForResponse == true)
            throw new BackgroundResultReadyException();
          continue;
        }
        if (ProviderRequests.IsResponseRetraction(update)) {
          // Retract the discarded attempt before beginning the replacement response wait.
          SetModelPhase(null);
          subagentActivity?.RetractResponse();
          await response.RetractAsync();
          if (contextEstimate is not null)
            await contextEstimate.ResetOutputAsync();
          outputObserved = false;
          SetModelPhase(ModelWorkingPhase.WaitingForResponse);
          continue;
        }
        if (update.FinishReason is not null) {
          SetModelPhase(null);
        } else if ((timing is not null || activity is not null) && ReadModelPhase(update) is { } phase) {
          timing?.ObserveModelPhase(phase);
          activity?.ObserveModelPhase(phase);
        }
        outputObserved |= update.Contents.Any(content => content is not UsageContent);
        await response.AddUpdateAsync(update);
        subagentActivity?.Observe(update);
        if (contextEstimate is not null)
          await contextEstimate.ObserveAsync(update);
      }

      pendingRead = null;
      SetModelPhase(null);
      cancellation.ThrowIfCancellationRequested();
      await response.FinishAsync();
    } catch (Exception exception) {
      SetModelPhase(null);
      failure = exception;
    }

    await CancelAndCloseResponseAsync(requestStop, pendingRead, updates, failure);
    return (failure, outputObserved);

    void SetModelPhase(ModelWorkingPhase? phase) {
      timing?.SetModelPhase(phase);
      activity?.SetModelPhase(phase);
    }
  }

  private static ModelWorkingPhase? ReadModelPhase(ChatResponseUpdate update) {
    for (int i = update.Contents.Count - 1; i >= 0; i--) {
      switch (update.Contents[i]) {
        case TextReasoningContent { Text.Length: > 0 }:
          return ModelWorkingPhase.Reasoning;
        case TextContent { Text.Length: > 0 }:
          return ModelWorkingPhase.Generation;
        case FunctionCallContent or DataContent:
          return ModelWorkingPhase.Unclassified;
      }
    }
    return update.AdditionalProperties?.ContainsKey(RequestContextEstimate.ToolArgumentDeltaProperty) == true
        ? ModelWorkingPhase.Unclassified : null;
  }

  private static async Task<bool> WaitForUpdateAndFlushAsync(LlmResponseWriter writer,
      LlmResponseWriter? reasoningWriter, Task<bool> pendingRead, RequestContextEstimate? contextEstimate,
      CancellationToken cancellation) {
    // Drain already available updates together. At the first gap, show text without
    // waiting for the batching deadline or adding a write to a fully buffered reply.
    bool flushFirst = !pendingRead.IsCompleted &&
        (writer.FirstChunkPending || reasoningWriter?.FirstChunkPending == true);
    Task? outputDelay = flushFirst ? Task.CompletedTask : Earliest(writer.FlushDelay, reasoningWriter?.FlushDelay);
    Task? contextDelay = contextEstimate?.FlushDelay;
    Task? delay = Earliest(outputDelay, contextDelay);
    while (delay is not null && (delay.IsCompleted || await Task.WhenAny(pendingRead, delay) != pendingRead)) {
      cancellation.ThrowIfCancellationRequested();
      // Flushing clears the deadline; only another update can start a new one.
      if (outputDelay?.IsCompleted == true) {
        await writer.FlushAsync();
        if (reasoningWriter is not null) await reasoningWriter.FlushAsync();
      }
      if (contextDelay?.IsCompleted == true)
        await contextEstimate!.FlushAsync();

      outputDelay = Earliest(writer.FlushDelay, reasoningWriter?.FlushDelay);
      contextDelay = contextEstimate?.FlushDelay;
      delay = Earliest(outputDelay, contextDelay);
    }

    return await pendingRead;
  }

  private static Task? Earliest(Task? first, Task? second) {
    if (first is null || second is null) return first ?? second;
    if (second.IsCompleted) return second;
    return first.IsCompleted ? first : Task.WhenAny(first, second);
  }

  // Attempts every step even when an earlier one fails. A cleanup failure leaves the
  // execution unsettled, so it is thrown to the owner instead of becoming a failed request.
  private static async Task CancelAndCloseResponseAsync(CancellationTokenSource requestStop,
      Task<bool>? pendingRead, IAsyncEnumerator<ChatResponseUpdate>? updates, Exception? requestFailure) {
    Exception? cancelFailure = await CaptureFailureAsync(() => new ValueTask(requestStop.CancelAsync()));
    if (pendingRead is not null) {
      // A read abandoned by cancellation is expected to fail. Wait for it anyway,
      // because the enumerator must be idle before it is disposed.
      _ = await CaptureFailureAsync(() => new ValueTask(pendingRead));
    }

    Exception? updatesFailure = updates is null ? null : await CaptureFailureAsync(updates.DisposeAsync);
    if (cancelFailure is null && updatesFailure is null)
      return;

    Exception?[] failures = [requestFailure, cancelFailure, updatesFailure];
    throw new AggregateException("The request could not be cleaned up.", failures.OfType<Exception>());
  }

  private static async Task<Exception?> CaptureFailureAsync(Func<ValueTask> action) {
    try {
      await action();
      return null;
    } catch (Exception exception) {
      return exception;
    }
  }
}
