using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Extensions.AI;
using Urd.Core.Concurrency;
using Urd.Core.Storage;
using Urd.Core.Sessions;
using Urd.Core.Usage;

namespace Urd.Core.Providers;

// Tracks provider requests and drains cancellation before releasing borrowed transport and storage.
internal sealed class ProviderRequests(
    AsyncLock gate, ProviderStorage storage, ModelSettingsStorage modelSettings, OpenAIInferenceClient inference,
    AnthropicInferenceClient anthropic, Func<Guid, long, CancellationToken, Task<ProviderState>> getCredentials,
    Action throwIfStopping, Action<ProviderState> ensureAvailable, Action<ProviderState> requireCurrentGrant,
    UsageStorage usage, ModelPriceCatalog? prices, TimeProvider retryClock, Action<ProviderDiagnostic>? diagnose,
    Action onHealthAttention) {
  internal const string RetractPartialResponseProperty = "urd.retract_partial_response";
  internal const string NotifyAttemptStartProperty = "urd.notify_attempt_start";
  internal const string BackgroundResultProperty = "urd.background_result";
  internal const string RateLimitStatusProperty = "urd.rate_limit_retry_status";
  private static readonly ChatResponseUpdate responseRetraction = new();
  private static readonly ChatResponseUpdate attemptStart = new();
  private readonly List<ProviderRequest> requests = [];
  private readonly ConcurrentDictionary<Guid, ProviderHealth> healthByConnection = new();

  internal ProviderHealthSnapshot ReadHealth(Guid connectionId) =>
      healthByConnection.TryGetValue(connectionId, out ProviderHealth? health) ? health.Read() : ProviderHealthSnapshot.Empty;

  internal bool IsInferenceDown(Guid connectionId) =>
      healthByConnection.TryGetValue(connectionId, out ProviderHealth? health) && health.IsDown();

  internal static bool IsResponseRetraction(ChatResponseUpdate update) => ReferenceEquals(update, responseRetraction);
  internal static bool IsAttemptStart(ChatResponseUpdate update) => ReferenceEquals(update, attemptStart);

  internal async Task<T> RunRequestAsync<T>(Guid connectionId,
      Func<ProviderState, CancellationToken, Task<T>> operation, CancellationToken cancellationToken,
      long? expectedGeneration = null) {
    var (request, generation) = await BeginRequestAsync(connectionId, cancellationToken);
    try {
      if (expectedGeneration is not null && generation != expectedGeneration)
        throw new ProviderOperationException(ProviderFailure.ConnectionChanged);
      ProviderState state = await getCredentials(connectionId, generation, request.Cancellation.Token);
      request.Cancellation.Token.ThrowIfCancellationRequested();
      T result = await operation(state, request.Cancellation.Token);
      using var held = await gate.AcquireAsync(request.Cancellation.Token);
      request.Cancellation.Token.ThrowIfCancellationRequested();
      requireCurrentGrant(state);
      return result;
    } finally {
      await FinishRequestAsync(request, cancellationToken: CancellationToken.None);
    }
  }

  internal async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
      Provider provider, LlmApi? modelApi, IEnumerable<ChatMessage> messages, ChatOptions options,
      [EnumeratorCancellation] CancellationToken cancellationToken) {
    IReadOnlyList<ChatMessage> input = messages as IReadOnlyList<ChatMessage> ?? messages.ToArray();
    UsageContext? owner = UsageContext.Read(options);
    while (true) {
      ProviderPauseException? paused = null;
      await using (var stream = SendAsync(provider, modelApi, input, options, cancellationToken)
          .GetAsyncEnumerator(cancellationToken)) {
        while (true) {
          bool hasUpdate;
          try {
            hasUpdate = await stream.MoveNextAsync();
          } catch (ProviderPauseException signal) {
            paused = signal;
            break;
          }
          if (!hasUpdate)
            yield break;
          yield return stream.Current;
        }
      }
      cancellationToken.ThrowIfCancellationRequested();
      if (owner?.WaitForResume is not { } waitForResume)
        throw paused.Failure;
      owner.ObserveProviderWait?.Invoke(ProviderWaitReason.ManualPause, null);
      try {
        await waitForResume(paused.Cause, owner.Purpose, cancellationToken);
      } finally {
        owner.ObserveProviderWait?.Invoke(null, null);
      }
    }
  }

  private async IAsyncEnumerable<ChatResponseUpdate> SendAsync(Provider provider, LlmApi? modelApi,
      IReadOnlyList<ChatMessage> input, ChatOptions options, [EnumeratorCancellation] CancellationToken cancellationToken) {
    ProviderConnection expectedBinding = provider.Connection;
    var (request, generation) = await BeginRequestAsync(expectedBinding.Id, cancellationToken,
        Timeout.InfiniteTimeSpan, expectedBinding);
    ChatResponseUpdate? completion = null;
    ProviderState? completedState = null;
    ProviderDiagnostic? socketRecovery = null;
    try {
      CancellationToken token = request.Cancellation.Token;
      ChatOptions prepared = UsageStream.PrepareOptions(options, out UsageContext context);
      Func<DateTimeOffset?, Task>? publishRetry = TakeRetryStatus(prepared);
      string? imageModel = options.ModelId is { Length: > 0 and <= 256 } modelId && !modelId.Any(char.IsControl)
          && input.Any(message => message.Contents.Any(ContainsImage)) ? modelId : null;
      bool canRetract = prepared.AdditionalProperties?.Remove(RetractPartialResponseProperty, out object? retract) == true
          && retract is true;
      bool notifyAttemptStart = prepared.AdditionalProperties?.Remove(NotifyAttemptStartProperty) == true;
      ProviderOperationException? previousFailure = null;
      long? fallbackCredentialVersion = null;
      bool immediateFallback = false;
      bool retriedSilentTransport = false;
      Action<OpenAIInferenceClient.SocketLoss>? reportSocketLoss = expectedBinding.SupportsResponsesSocket
          ? PlanSocketFallback : null;
      int attemptNumber = 0;
      while (completedState is null) {
        ProviderHealth health = await CurrentHealthAsync(expectedBinding.Id, token);
        ProviderHealth.Attempt attempt;
        try {
          attempt = await health.EnterAsync(context.SessionId, previousFailure is not null ? attemptNumber + 1 : null,
              immediateFallback,
              previousFailure?.Failure == ProviderFailure.RateLimited ? publishRetry : null, token,
              context.ObserveProviderWait);
        } catch (ProviderHealth.InvalidatedException) {
          continue;
        } catch (ProviderHealth.OutageException outage) {
          if (!await IsCurrentHealthAsync(expectedBinding.Id, health, token))
            continue;
          throw new ProviderPauseException(CreatePause(PauseReason.Outage, storage.Get(expectedBinding.Id).Connection, health),
              new(outage.Reason, "The provider did not make progress within ten minutes."));
        }
        using var admitted = attempt;
        var (state, transport, wireOptions) = await PrepareInferenceAsync(provider, generation, prepared,
            modelApi, imageModel, token);
        if (!await IsCurrentHealthAsync(expectedBinding.Id, health, token))
          continue;
        // Token-only refresh preserves the generation, but resets the run's HTTPS latch.
        // Don't silently open another socket under a new token during recovery.
        if (fallbackCredentialVersion is { } version && state.CredentialVersion != version)
          throw new ProviderOperationException(ProviderFailure.ConnectionChanged);
        ProviderOperationException? rejected;
        bool observed = false;
        bool hasNativeProgress = transport.Connection.Api == LlmApi.AnthropicMessages;
        // Retraction can lead to a pause or failure, not just a retry. Only let the
        // consumer refresh silent input after admission and before sending it.
        if (notifyAttemptStart)
          yield return attemptStart;
        attemptNumber++;
        immediateFallback = false;
        await using (var stream = ObserveInference(transport, input, wireOptions, context, attempt, reportSocketLoss)
            .GetAsyncEnumerator(token)) {
          var read = await ReadUpdateAsync(stream, state, imageModel, token);
          while (read.HasUpdate) {
            ChatResponseUpdate update = stream.Current;
            if (completion is not null)
              throw new ProviderOperationException(ProviderFailure.InvalidProviderResponse);
            if (HasOutput(update)) {
              observed = true;
              if (!hasNativeProgress)
                attempt.RecordProgress();
            }
            if (update.FinishReason is not null)
              completion = update;
            else
              yield return update;
            read = await ReadUpdateAsync(stream, state, imageModel, token);
          }
          rejected = read.Rejected;
        }
        token.ThrowIfCancellationRequested();
        if (rejected is null && completion is not null) {
          attempt.Succeed();
          completedState = state;
          continue;
        }
        rejected ??= ProviderOperationException.StreamInterrupted();
        attempt.Fail(rejected);
        if (observed && !canRetract)
          throw rejected;
        previousFailure = rejected;
        // Native tool drafts and estimates can change even when no update was yielded.
        // Retraction runs on the consumer's enumeration loop, never concurrently with its flush.
        if (canRetract) {
          completion = null;
          yield return responseRetraction;
        }
        // A lost heartbeat gets one replacement after cleanup and retraction. A model
        // that used the full inference wait must not be replayed automatically.
        if (rejected.FailureKind == ProviderFailureKind.TransportStalled && !retriedSilentTransport) {
          retriedSilentTransport = true;
          continue;
        }
        if (immediateFallback) {
          fallbackCredentialVersion = state.CredentialVersion;
          continue;
        }
        if (rejected.FailureKind != ProviderFailureKind.Transient) {
          using var held = await gate.AcquireAsync(token);
          token.ThrowIfCancellationRequested();
          requireCurrentGrant(state);
          var reason = rejected.FailureKind == ProviderFailureKind.Quota ? PauseReason.Quota : PauseReason.Outage;
          StreamTimeout? timeout = rejected.FailureKind switch {
            ProviderFailureKind.Stalled => StreamTimeout.Model,
            ProviderFailureKind.TransportStalled => StreamTimeout.Transport,
            _ => null
          };
          // A grant change can retire the health tracker between request cleanup and pause
          // registration. It cannot establish that replaying a sent request is safe.
          PauseCause pause = rejected.FailureKind is ProviderFailureKind.Uncertain or ProviderFailureKind.Stalled
              ? new(reason, state.Connection.Id, state.Connection.Name, static () => true, timeout)
              : CreatePause(reason, state.Connection, health, timeout);
          throw new ProviderPauseException(pause, rejected);
        }
      }

      void PlanSocketFallback(OpenAIInferenceClient.SocketLoss loss) {
        loss.Run.UseHttps();
        if (loss.Diagnostic is { } diagnostic) {
          var retrying = diagnostic with { Recovery = ProviderRecovery.RetryingOnHttps, RecoveryId = Guid.NewGuid() };
          ReportRecovery(retrying);
          socketRecovery = retrying;
        }
        immediateFallback = true;
      }
    } finally {
      if (socketRecovery is null) {
        await FinishRequestAsync(request, completedState, cancellationToken);
      } else {
        await FinishSocketRecoveryAsync(request, completedState, socketRecovery, cancellationToken);
      }
    }
    // No executable calls or native-context completion escape before the manager accepts the result.
    yield return completion!;
  }

  private PauseCause CreatePause(PauseReason reason, ProviderConnection connection, ProviderHealth health,
      StreamTimeout? timeout = null) => new(reason, connection.Id, connection.Name,
          () => healthByConnection.TryGetValue(connection.Id, out var current) && ReferenceEquals(current, health), timeout);

  private async Task<(ProviderState State, ProviderState Transport, ChatOptions Options)> PrepareInferenceAsync(
      Provider provider, long generation, ChatOptions options, LlmApi? modelApi, string? imageModel,
      CancellationToken cancellationToken) {
    try {
      ProviderState state = await getCredentials(provider.Connection.Id, generation, cancellationToken);
      cancellationToken.ThrowIfCancellationRequested();
      RequireImagesAllowed(state, imageModel);
      var (transport, wireOptions) = provider.SelectInference(state, options, modelApi);
      return (state, transport, wireOptions);
    } catch (ProviderOperationException failure) when (IsUnavailableBinding(failure)) {
      throw ProviderOperationException.FromModelAdmissionFailure(failure);
    }
  }

  private async Task FinishSocketRecoveryAsync(ProviderRequest request, ProviderState? completedState,
      ProviderDiagnostic socketRecovery, CancellationToken cancellationToken) {
    bool cancelled = request.Cancellation.Token.IsCancellationRequested;
    ProviderRecovery outcome = ProviderRecovery.HttpsRetryFailed;
    try {
      await FinishRequestAsync(request, completedState, cancellationToken);
      if (completedState is not null)
        outcome = ProviderRecovery.HttpsRetrySucceeded;
    } finally {
      if (outcome == ProviderRecovery.HttpsRetryFailed && (cancelled || cancellationToken.IsCancellationRequested))
        outcome = ProviderRecovery.HttpsRetryCancelled;
      ReportRecovery(socketRecovery with { Recovery = outcome });
    }
  }

  private void ReportRecovery(ProviderDiagnostic diagnostic) {
    try {
      diagnose?.Invoke(diagnostic);
    } catch (Exception) {
      // Recovery and acceptance must not depend on a diagnostic sink.
    }
  }

  // Share the conversation adapter and accounting, without joining conversation health or pause/retry policy.
  internal async Task<ProviderModelTestResult> TestModelAsync(ProviderState state, string modelId, CancellationToken token) {
    const int previewLimit = 4096;
    var provider = new Provider(state.Connection, this);
    ChatMessage[] input = [new(ChatRole.User, "Reply with one short greeting.")];
    var (transport, options) = provider.SelectInference(state, new() { ModelId = modelId }, null);
    var preview = new StringBuilder();
    UsageDetails? counts = null;
    bool truncated = false, completed = false;
    await foreach (ChatResponseUpdate update in ObserveInference(transport, input, options, new(null, null, "provider test"))
        .WithCancellation(token).ConfigureAwait(false)) {
      if (completed)
        throw new ProviderOperationException(ProviderFailure.InvalidProviderResponse);
      if (update.FinishReason is { } finish) {
        if (finish != ChatFinishReason.Stop)
          throw new ProviderOperationException(ProviderFailure.IncompleteResponse);
        completed = true;
      }
      foreach (string text in update.Contents.OfType<TextContent>().Select(part => part.Text)) {
        int length = Math.Min(previewLimit - preview.Length, text.Length);
        preview.Append(text.AsSpan(0, length));
        truncated |= length < text.Length;
      }
      foreach (UsageContent reported in update.Contents.OfType<UsageContent>())
        (counts ??= new()).Add(reported.Details);
    }
    if (!completed)
      throw new ProviderOperationException(ProviderFailure.IncompleteResponse);
    return new(state.Connection.Id, modelId, preview.ToString(), truncated,
        counts is null ? null : ProviderTokenUsage.ToProviderUsage(counts));
  }

  private UsageStream ObserveInference(ProviderState state, IReadOnlyList<ChatMessage> input, ChatOptions options,
      UsageContext context, ProviderHealth.Attempt? attempt = null, Action<OpenAIInferenceClient.SocketLoss>? reportSocketLoss = null) {
    PromptCacheCapture? cache = context.PromptCache is { } scope
        ? new(scope.Monitor, scope.Stamp, state, options.ModelId!) : null;
    Action? recordProgress = attempt is null ? null : attempt.RecordProgress;
    Action<DateTimeOffset?>? onSlowStream = state.Connection.Route == ProviderRoute.ChatGpt &&
        attempt is not null && context.WaitForResume is not null ? attempt.SetSlowStream : null;
    return UsageStream.Observe((usageId, ct) => (state.Connection.Api == LlmApi.AnthropicMessages
        ? anthropic.GetStreamingResponseAsync(state, input, options, ct, attempt?.IsProbe == true, retryClock, recordProgress)
        : inference.GetStreamingResponseAsync(state, input, options, ct, cache, retryClock, reportSocketLoss,
            usageId, onSlowStream)).GetAsyncEnumerator(ct),
        usage, state.Connection, input, options, context, prices, cache, state.Catalog);
  }

  private async ValueTask<(bool HasUpdate, ProviderOperationException? Rejected)> ReadUpdateAsync(
      IAsyncEnumerator<ChatResponseUpdate> stream, ProviderState state, string? imageModel,
      CancellationToken cancellationToken) {
    try {
      return (await stream.MoveNextAsync(), null);
    } catch (ProviderOperationException failure) when (failure.FailureKind is
        ProviderFailureKind.Transient or ProviderFailureKind.Quota or ProviderFailureKind.Stalled or
        ProviderFailureKind.TransportStalled or ProviderFailureKind.Uncertain or ProviderFailureKind.SocketRejected) {
      return (false, failure);
    } catch (ProviderOperationException failure) when (imageModel is not null && failure.Failure == ProviderFailure.ImageInputUnsupported) {
      using var held = await gate.AcquireAsync(cancellationToken);
      cancellationToken.ThrowIfCancellationRequested();
      throwIfStopping();
      requireCurrentGrant(state);
      modelSettings.RecordImageRejection(state.Connection.Id, imageModel);
      throw;
    }
  }

  private void RequireImagesAllowed(ProviderState state, string? imageModel) {
    if (imageModel is null) return;
    if (state.Catalog?.Models.Any(model => model.Id == imageModel && model.SupportsImages == false) == true)
      throw new ProviderOperationException(ProviderFailure.ImageInputUnsupported,
          "The provider lists this model as text-only. Select a model that accepts images.");
    if (modelSettings.ImagesDisabled(state.Connection.Id, imageModel))
      throw new ProviderOperationException(ProviderFailure.ImageInputUnsupported,
          "Image input is disabled for this model. Reload Urd and reselect the model to update this chat, or enable Images in model settings.");
  }

  private static Func<DateTimeOffset?, Task>? TakeRetryStatus(ChatOptions options) {
    if (options.AdditionalProperties is not { } properties || !properties.TryGetValue(RateLimitStatusProperty, out object? value))
      return null;
    properties.Remove(RateLimitStatusProperty);
    return (Func<DateTimeOffset?, Task>)value!;
  }

  // Some tool argument progress arrives without AIContent. Only dedicated usage updates are safe to replay past.
  private static bool HasOutput(ChatResponseUpdate update) => update.FinishReason is not null
      || update.Contents.Count == 0 || update.Contents.Any(content => content is not UsageContent);

  private static bool ContainsImage(AIContent content) => content switch {
    DataContent data => data.HasTopLevelMediaType("image"),
    FunctionResultContent { Result: IReadOnlyList<AIContent> parts } => parts.OfType<DataContent>()
        .Any(part => part.HasTopLevelMediaType("image")),
    _ => false
  };

  private async Task<(ProviderRequest Request, long Generation)> BeginRequestAsync(Guid connectionId,
      CancellationToken cancellationToken, TimeSpan? timeout = null, ProviderConnection? expectedBinding = null) {
    using var held = await gate.AcquireAsync(cancellationToken);
    throwIfStopping();
    ProviderState state = LoadRequestBinding(connectionId, expectedBinding);
    var request = new ProviderRequest(connectionId, timeout, cancellationToken);
    requests.Add(request);
    return (request, state.Generation);
  }

  // Check availability before admitting a request, not after output has been received.
  private ProviderState LoadRequestBinding(Guid connectionId, ProviderConnection? expectedBinding) {
    try {
      ProviderState state = storage.Get(connectionId);
      ensureAvailable(state);
      if (expectedBinding is not null && !ProviderManager.SameBinding(state.Connection, expectedBinding))
        throw new ProviderOperationException(ProviderFailure.ConnectionChanged);
      return state;
    } catch (KeyNotFoundException) when (expectedBinding is not null) {
      throw ProviderOperationException.FromModelAdmissionFailure(new(ProviderFailure.ConnectionChanged,
          "The selected provider was removed."));
    } catch (ProviderOperationException failure) when (expectedBinding is not null && IsUnavailableBinding(failure)) {
      throw ProviderOperationException.FromModelAdmissionFailure(failure);
    }
  }

  private static bool IsUnavailableBinding(ProviderOperationException failure) => failure.Failure is
      ProviderFailure.ConnectionChanged or ProviderFailure.Disconnecting or ProviderFailure.AuthenticationRequired or
      ProviderFailure.PlanAccessDenied;

  private async Task FinishRequestAsync(ProviderRequest request, ProviderState? completedState = null,
      CancellationToken cancellationToken = default) {
    bool drained = false;
    try {
      await request.Cancellation.CancelAsync();
      drained = true;
    } finally {
      using var held = await gate.AcquireAsync(CancellationToken.None);
      try {
        if (drained && completedState is not null) {
          cancellationToken.ThrowIfCancellationRequested();
          throwIfStopping();
          requireCurrentGrant(completedState);
        }
      } finally {
        requests.Remove(request);
        request.Cancellation.Dispose();
        request.Finished.TrySetResult();
      }
    }
  }

  private async Task<ProviderHealth> CurrentHealthAsync(Guid connectionId, CancellationToken cancellationToken) {
    using var held = await gate.AcquireAsync(cancellationToken);
    cancellationToken.ThrowIfCancellationRequested();
    throwIfStopping();
    return healthByConnection.GetOrAdd(connectionId, _ => new(retryClock, Random.Shared.NextDouble, onHealthAttention));
  }

  private async Task<bool> IsCurrentHealthAsync(Guid connectionId, ProviderHealth health, CancellationToken cancellationToken) {
    using var held = await gate.AcquireAsync(cancellationToken);
    cancellationToken.ThrowIfCancellationRequested();
    return healthByConnection.TryGetValue(connectionId, out ProviderHealth? current) && ReferenceEquals(current, health);
  }

  // Caller holds the shared guard. Retired trackers wake their admissions and ignore late observations.
  internal void InvalidateHealth(Guid connectionId) {
    if (healthByConnection.TryRemove(connectionId, out ProviderHealth? health))
      health.Invalidate();
  }

  // Caller holds the shared guard; callbacks and joins do not execute synchronously under it.
  internal Task Cancel(Guid? connectionId = null) {
    // Binding/grant replacement detaches old observations as well as cancelling old requests.
    if (connectionId is { } id) {
      InvalidateHealth(id);
    } else {
      foreach (ProviderHealth health in healthByConnection.Values)
        health.Invalidate();
      healthByConnection.Clear();
    }
    return Task.WhenAll(requests.Where(request => connectionId is null || request.ConnectionId == connectionId)
        .Select(request => Task.WhenAll(request.Cancellation.CancelAsync(), request.Finished.Task)));
  }
}
