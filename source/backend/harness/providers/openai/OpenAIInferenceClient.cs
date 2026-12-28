using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Chat;
using OpenAI.Responses;
using Urd.Core.Execution;
using Urd.Core.Usage;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;

#pragma warning disable OPENAI001, MEAI001 // Pinned official native streaming adapters.

namespace Urd.Core.Providers;

// One streaming exchange. The manager owns credentials, cancellation and the borrowed transport.
internal sealed class OpenAIInferenceClient(HttpClient httpClient, TimeSpan? readTimeout = null,
    Func<string, Guid?, CancellationToken, Task<WebSocket>>? connectSocket = null,
    Action<ProviderDiagnostic>? diagnose = null, TimeProvider? readClock = null) {
  private static readonly TimeSpan defaultReadTimeout = TimeSpan.FromMinutes(2);

  internal async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(ProviderState state,
      IEnumerable<ChatMessage> messages, ChatOptions options,
      [EnumeratorCancellation] CancellationToken cancellationToken, PromptCacheCapture? promptCache = null,
      TimeProvider? clock = null, Action<ProviderDiagnostic>? planHttpsRetry = null, Guid? usageId = null,
      Action<DateTimeOffset?>? onSlowStream = null) {
    bool chatGpt = state.Connection.Route == ProviderRoute.ChatGpt;
    using var transportStop = chatGpt && readTimeout is null
        ? new ProviderCancellation(Timeout.InfiniteTimeSpan, readClock, cancellationToken) : null;
    using var readStop = new ProviderCancellation(Timeout.InfiniteTimeSpan, readClock, transportStop?.Token ?? cancellationToken);
    // Remove internal controls from one private copy, not the caller's retry options.
    if (options.AdditionalProperties is { } properties) {
      options = options.Clone();
      options.AdditionalProperties = new(properties);
    }
    Guid? sessionId = TakeProperty(options, ModelConversation.SessionIdProperty) as Guid?;
    ResponsesSocketRun? socketRun = TakeProperty(options, ResponsesSocketRun.PropertyName) as ResponsesSocketRun;
    var progress = new InferenceStreamProgress(readStop, readTimeout ?? defaultReadTimeout, chatGpt ? sessionId : null,
        transportStop, readClock) { Transport = state.Connection.Endpoint.Scheme };
    if ((transportStop is not null || socketRun is not null && connectSocket is not null) && (diagnose is not null || onSlowStream is not null))
      progress.Activity = new(readClock ?? TimeProvider.System, usageId, onSlowStream, diagnose is null ? null : ReportActivity);
    await using var stream = ReadExchangeAsync(state, messages, options, readStop, progress, sessionId, socketRun,
        promptCache, clock, cancellationToken).GetAsyncEnumerator(cancellationToken);
    while (true) {
      try {
        if (!await stream.MoveNextAsync().ConfigureAwait(false))
          break;
      } catch (ProviderOperationException failure) when (!cancellationToken.IsCancellationRequested) {
        string stage = failure.FailureKind switch {
          ProviderFailureKind.TransportStalled => "stream-transport-timeout",
          ProviderFailureKind.Stalled => "stream-idle-timeout",
          _ when failure.IsReadTimeout => $"{progress.Stage}-timeout",
          _ => progress.Stage
        };
        ProviderDiagnostic? diagnostic = diagnose is null && planHttpsRetry is null ? null : CreateDiagnostic(state.Connection, sessionId,
            progress.Transport, stage, failure.Failure, failure.DiagnosticCause, progress);
        if (diagnostic is not null && (failure.HitOutputLimit || failure.ArgumentRejection is not null)) {
          diagnostic = diagnostic with {
            CompletedOutputLimit = failure.OutputLimit, RecoveryId = failure.OutputRecoveryId,
            OpaqueReasoningItems = failure.OpaqueReasoningItems, ArgumentRejection = failure.ArgumentRejection
          };
        }
        if (diagnostic is not null && failure.FailureKind is ProviderFailureKind.Stalled or ProviderFailureKind.TransportStalled)
          diagnostic = diagnostic with { HttpStatus = progress.HttpStatus, StreamActivity = progress.ReadActivity() };
        // A dropped reply can still have consumed usage. Keep that classification separate
        // from permission to replace the request once, after the consumer retracts output.
        bool sent = progress.Socket?.SendStarted == true || progress.IsHttpsFallback;
        bool uncertain = sent && !failure.IsRetryableRateLimit && (failure.IsInvalidSocketEvent ||
            failure.FailureKind is ProviderFailureKind.Transient or ProviderFailureKind.TransportStalled);
        if (planHttpsRetry is not null && CanRetryOverHttps(progress, failure, uncertain)) {
          socketRun?.UseHttps();
          planHttpsRetry(diagnostic!);
        } else {
          if (uncertain && progress.Socket is { } socket) {
            socket.ScheduleHttpFallback(state);
            if (diagnostic is not null) diagnostic = diagnostic with { Recovery = ProviderRecovery.SkippedAfterSend };
          }
          if (diagnostic is not null) Report(diagnostic);
        }
        if (uncertain) throw failure.UncertainOutcome();
        throw;
      }
      yield return stream.Current;
    }

    void ReportActivity(string stage, ProviderStreamActivity activity) =>
        Report(CreateDiagnostic(state.Connection, sessionId, progress.Transport, stage, null, null, progress)
            with { HttpStatus = progress.HttpStatus, StreamActivity = activity });
  }

  private void Report(ProviderDiagnostic diagnostic) {
    try {
      diagnose?.Invoke(diagnostic);
    } catch (Exception) {
      // Diagnostics must not replace a classified provider failure.
    }
  }

  private static bool CanRetryOverHttps(InferenceStreamProgress progress, ProviderOperationException failure, bool uncertain) {
    if (failure.FailureKind is ProviderFailureKind.SocketRejected or ProviderFailureKind.Stalled or ProviderFailureKind.TransportStalled)
      return true;
    if (!uncertain) return progress.Socket is { SendStarted: false } && failure.IsSocketConnectionLost;
    // Protocol, policy and application-specific closes aren't evidence of a temporary outage.
    return !failure.IsInvalidSocketEvent && failure.DiagnosticCause?.WebSocketCloseStatus is
        null or 1000 or 1001 or 1005 or 1006 or 1011 or 1012 or 1013 or 1014;
  }

  private static ProviderDiagnostic CreateDiagnostic(ProviderConnection connection, Guid? sessionId, string transport,
      string stage, ProviderFailure? failure, ProviderDiagnostic.Cause? cause, InferenceStreamProgress? progress = null) =>
      new(connection.Route, connection.Id, sessionId, transport, stage, failure,
          cause?.HttpStatus, cause?.ExceptionType, cause?.HttpRequestError, cause?.SocketError,
          cause?.WebSocketError, cause?.WebSocketReceiveFailure) {
        WireTerminal = progress?.WireTerminal,
        SdkTerminal = progress?.SdkTerminal,
        StreamFailure = progress?.StreamFailure,
        StreamActivity = progress?.StreamFailure is null && progress?.Socket is null ? null : progress?.ReadActivity(),
        WebSocketCloseStatus = cause?.WebSocketCloseStatus,
        WebSocketReused = progress?.Socket?.ReusedConnection,
        WebSocketContinuation = progress?.Socket is { SendStarted: true } socket ? socket.UsedContinuation : null,
        WebSocketFrameBytes = progress?.Socket is { SendStarted: true } sent ? sent.RequestBytes : null
      };

  private async IAsyncEnumerable<ChatResponseUpdate> ReadExchangeAsync(ProviderState state,
      IEnumerable<ChatMessage> messages, ChatOptions options, ProviderCancellation readStop,
      InferenceStreamProgress progress, Guid? sessionId, ResponsesSocketRun? socketRun, PromptCacheCapture? promptCache,
      TimeProvider? clock, [EnumeratorCancellation] CancellationToken cancellationToken) {
    HttpClient? turnClient = null;
    bool accepted = false;
    try {
      IChatClient client;
      IReadOnlyList<ChatMessage> history;
      ChatOptions wireOptions;
      LlmProviderScope scope;
      RequestContextEstimate? estimate;
      ToolDraftBuffer? drafts;
      Task? backgroundResult;
      try {
        cancellationToken.ThrowIfCancellationRequested();
        estimate = TakeProperty(options, RequestContextEstimate.PropertyName) as RequestContextEstimate;
        drafts = TakeProperty(options, ToolDraftBuffer.PropertyName) as ToolDraftBuffer;
        backgroundResult = TakeProperty(options, ProviderRequests.BackgroundResultProperty) as Task;
        wireOptions = ProviderModelOptions.Prepare(state.Connection, options);
        scope = new(state.Connection.Id, state.Generation, state.Connection.Api, options.ModelId!);
        IReadOnlyList<ChatMessage>? input = estimate is null ? null : messages as IReadOnlyList<ChatMessage> ?? messages.ToArray();
        history = LlmMessageProjection.Prepare(input ?? messages, scope,
            chatGptTools: state.Connection.Route == ProviderRoute.ChatGpt);
        // ChatGPT's Responses endpoint rejects system messages, including saved starting context.
        if (state.Connection.Route == ProviderRoute.ChatGpt)
          history = history.Select(ForChatGpt).ToArray();
        if (connectSocket is not null && socketRun is not null && sessionId is Guid id && state.Connection.SupportsResponsesSocket) {
          turnClient = await socketRun.OpenTurnAsync(state, id, connectSocket, cancellationToken,
              diagnose is null ? null : error => Report(CreateDiagnostic(state.Connection, sessionId, "websocket",
                  "handshake-fallback", ProviderFailure.ProviderUnavailable, ProviderDiagnostic.Describe(error, null))),
              terminal => progress.WireTerminal = terminal, progress.Activity).ConfigureAwait(false);
          if (turnClient is null) {
            progress.IsHttpsFallback = true;
          } else {
            progress.Transport = "websocket";
            progress.Socket = socketRun;
          }
        }
        PipelinePolicy? providerHeaders = state.Connection switch {
          { Route: ProviderRoute.GitHubCopilot } => new GitHubCopilotRequest(history),
          { IsOpenCodeGo: true } => new OpenCodeGoRequest(state.Credentials?.OpenCodeOrgId, sessionId ?? Guid.NewGuid()),
          _ => null
        };
        client = CreateClient(state, options.ModelId!, progress, turnClient ?? httpClient, providerHeaders,
            turnClient is null ? promptCache : null);
        if (estimate is not null && input is not null)
          estimate.Prepare(ContextEstimateInput(history, input, scope), options, input);
      } catch (Exception error) when (CanClassify(error, cancellationToken)) {
        throw ProviderOperationException.FromProviderError(error, contextWindow: true, credentials: state.Credentials);
      }

      using (client) {
        var guard = new ProviderStreamState(scope, options.Tools, state.Connection, state.Credentials, drafts, backgroundResult);
        IAsyncEnumerator<ChatResponseUpdate> stream;
        try {
          stream = client.GetStreamingResponseAsync(history, wireOptions, progress.Token).GetAsyncEnumerator(progress.Token);
        } catch (Exception error) when (CanClassify(error, cancellationToken)) {
          cancellationToken.ThrowIfCancellationRequested();
          throw ProviderOperationException.FromProviderError(error, contextWindow: true, credentials: state.Credentials,
              socketTransport: progress.Transport == "websocket", preStreamHttpStatus: progress.PreStreamHttpStatus, clock: clock);
        }
        var chat = new ChatStreamValidation(state.Connection.IsOpenRouter);
        try {
          while (await MoveNextAsync(stream, progress, state.Credentials, clock, cancellationToken).ConfigureAwait(false)) {
            ChatResponseUpdate nativeUpdate = stream.Current;
            if (diagnose is not null) {
              progress.SdkTerminal ??= nativeUpdate.RawRepresentation switch {
                StreamingResponseCompletedUpdate => ProviderStreamTerminalKind.Completed,
                StreamingResponseIncompleteUpdate => ProviderStreamTerminalKind.Incomplete,
                StreamingResponseFailedUpdate => ProviderStreamTerminalKind.ResponseFailed,
                StreamingResponseErrorUpdate => ProviderStreamTerminalKind.StandaloneError,
                _ => null
              };
            }
            if (nativeUpdate.RawRepresentation is not null)
              progress.RecordUpdate(IsModelProgress(nativeUpdate.RawRepresentation), nativeUpdate.RawRepresentation.GetType());
            if (scope.Api == LlmApi.OpenAIResponses)
              guard.ValidateResponseEnvelope(nativeUpdate.RawRepresentation);
            JsonElement chatDelta = default;
            bool accountingOnly = false;
            if (nativeUpdate.RawRepresentation is StreamingChatCompletionUpdate chunk) {
              accountingOnly = chat.Finished && chunk.FinishReason is not null;
              if (chat.Validate(chunk, out chatDelta) is { } failure) {
                var trailer = await OpenAIStreamTrailer.ReadChatUsageAsync(
                    stream, chat, readStop, readTimeout, cancellationToken).ConfigureAwait(false);
                if (trailer is not null) yield return UsageUpdate(stream.Current, trailer, chat.Finished);
                else if (failure == ProviderFailure.IncompleteResponse && ProviderTokenUsage.Read(chunk) is { } counts)
                  yield return UsageUpdate(nativeUpdate, counts, true);
                cancellationToken.ThrowIfCancellationRequested();
                throw new ProviderOperationException(failure);
              }
            }
            // Charge a failed envelope only after the guard has checked its response ID.
            if (nativeUpdate.RawRepresentation is not StreamingResponseFailedUpdate &&
                ProviderTokenUsage.Read(nativeUpdate.RawRepresentation) is { } usage) {
              nativeUpdate.Contents = nativeUpdate.Contents.Where(content => content is not UsageContent).ToList();
              yield return UsageUpdate(nativeUpdate, usage, chat.Finished);
            }

            if (accountingOnly) continue;
            BinaryData? toolArgumentDelta = estimate is not null && nativeUpdate.RawRepresentation is StreamingResponseFunctionCallArgumentsDeltaUpdate arguments
                ? arguments.Delta : null;
            ChatResponseUpdate? update;
            try {
              update = guard.Accept(nativeUpdate, chatDelta);
            } catch (Exception error) when (CanClassify(error, cancellationToken)) {
              throw ProviderOperationException.FromProviderError(error, contextWindow: true, credentials: state.Credentials);
            }
            if (guard.ResponseFailure is { } rejection) {
              progress.StreamFailure = new(rejection.DiagnosticCode, rejection.Exception.FailureKind, null);
              do {
                if (ProviderTokenUsage.Read(stream.Current.RawRepresentation) is { } counts)
                  yield return UsageUpdate(stream.Current, counts, chat.Finished);
              } while (await ReadFailureTrailerAsync(stream, readStop, progress, guard, cancellationToken).ConfigureAwait(false));
              break;
            }
            if (toolArgumentDelta is not null) {
              update ??= new(); // No visible output or tool execution yet.
              (update.AdditionalProperties ??= [])[RequestContextEstimate.ToolArgumentDeltaProperty] = toolArgumentDelta;
            }
            if (update is not null) yield return update;
          }
        } finally {
          try {
            await DisposeAsync(stream, progress, state.Credentials, cancellationToken).ConfigureAwait(false);
          } finally {
            // A timeout starts its own cancellation callbacks; join them before releasing the stream.
            await progress.DrainAsync().ConfigureAwait(false);
          }
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (progress.Socket is { ResponseStarted: false } socket &&
            guard.ResponseFailure?.RejectsSocketRequest(socket.UsedContinuation) == true)
          throw ProviderOperationException.SocketRejected();
        ChatResponseUpdate final;
        try {
          final = guard.Complete();
        } catch (Exception error) when (CanClassify(error, cancellationToken)) {
          var failure = ProviderOperationException.FromProviderError(error, contextWindow: true, credentials: state.Credentials);
          if (guard.InvalidArgumentsJson)
            failure.ArgumentRejection = ProviderArgumentRejection.InvalidArgumentsJson;
          throw failure;
        }
        // Calls and the positive finish are published only after native iteration AND cleanup.
        accepted = true;
        yield return final;
      }
    } finally {
      try {
        turnClient?.Dispose();
      } finally {
        if (turnClient is not null)
          socketRun!.EndTurn(accepted);
      }
    }
  }

  // Repeated status, queue and keep-alive events do not prove inference is moving.
  private static bool IsModelProgress(object update) => update is StreamingResponseOutputItemAddedUpdate
      or StreamingResponseOutputItemDoneUpdate or StreamingResponseOutputTextDeltaUpdate
      or StreamingResponseReasoningTextDeltaUpdate or StreamingResponseReasoningSummaryTextDeltaUpdate
      or StreamingResponseFunctionCallArgumentsDeltaUpdate or StreamingResponseRefusalDeltaUpdate
      or StreamingResponseCompletedUpdate or StreamingResponseIncompleteUpdate or StreamingResponseFailedUpdate
      or StreamingResponseErrorUpdate;

  private static ChatResponseUpdate UsageUpdate(ChatResponseUpdate update, UsageDetails usage, bool chatFinished) =>
      UsageReport.Snapshot(new(update.Role, [new UsageContent(usage)]) {
        ResponseId = update.ResponseId,
        MessageId = update.MessageId,
        ModelId = update.ModelId,
        CreatedAt = update.CreatedAt
      }, ProviderTokenUsage.IsFinal(update.RawRepresentation, chatFinished));

  private static object? TakeProperty(ChatOptions options, string key) =>
      options.AdditionalProperties?.Remove(key, out object? value) == true ? value : null;

  // Native Responses replay holds SDK objects. For those items, count the already decoded visible
  // content, not the opaque wire envelope or encrypted reasoning. Projection still owns the send.
  private static IEnumerable<ChatMessage> ContextEstimateInput(IReadOnlyList<ChatMessage> prepared,
      IReadOnlyList<ChatMessage> original, LlmProviderScope scope) => scope.Api == LlmApi.OpenAIResponses
      ? prepared.Select((message, index) => original[index].RawRepresentation is LlmProviderResponse response
          && response.Scope == scope ? original[index] : message)
      : prepared;

  private static ChatMessage ForChatGpt(ChatMessage message) {
    if (message.Role != ChatRole.System)
      return message;

    ChatMessage instruction = message.Clone();
    instruction.Role = new ChatRole("developer");
    return instruction;
  }

  private static IChatClient CreateClient(ProviderState state, string model, InferenceStreamProgress progress,
      HttpClient httpClient, PipelinePolicy? providerHeaders, PromptCacheCapture? promptCache) {
    var connection = state.Connection;
    var authentication = ProviderSdkAuthentication.Create(connection, state.Credentials);
    return connection.Api switch {
      LlmApi.OpenAIResponses => new ResponsesClient(authentication,
          Configure(new ResponsesClientOptions { Endpoint = connection.Endpoint })).AsIChatClient(),
      LlmApi.OpenAIChatCompletions => new ChatClient(model, authentication,
          Configure(new OpenAIClientOptions { Endpoint = connection.Endpoint })).AsIChatClient(),
      _ => throw new ProviderOperationException(ProviderFailure.InvalidProviderResponse)
    };

    T Configure<T>(T options) where T : ClientPipelineOptions {
      options.Transport = new HttpClientPipelineTransport(httpClient);
      options.RetryPolicy = new ClientRetryPolicy(0);
      options.NetworkTimeout = Timeout.InfiniteTimeSpan;
      if (promptCache is not null)
        options.AddPolicy(promptCache, PipelinePosition.BeforeTransport);
      options.AddPolicy(progress, PipelinePosition.BeforeTransport);
      if (providerHeaders is not null)
        options.AddPolicy(providerHeaders, PipelinePosition.BeforeTransport);
      return options;
    }
  }

  private async ValueTask<bool> ReadFailureTrailerAsync(IAsyncEnumerator<ChatResponseUpdate> stream,
      ProviderCancellation stop, InferenceStreamProgress progress, ProviderStreamState guard, CancellationToken ct) {
    try {
      if (!await OpenAIStreamTrailer.MoveNextAsync(stream, stop, readTimeout, ct).ConfigureAwait(false)) return false;
      object? native = stream.Current.RawRepresentation;
      if (progress.StreamFailure is { FollowingUpdate: null } failure)
        progress.StreamFailure = failure with { FollowingUpdate = native?.GetType().Name ?? "Adapted" };
      if (native is not null) progress.RecordUpdate(IsModelProgress(native), native.GetType());
      guard.AcceptFailureTrailer(native);
      return true;
    } catch (Exception error) when (CanClassify(error, ct)) {
      ct.ThrowIfCancellationRequested();
      if (progress.BodyCleanupFailed) throw ProviderOperationException.FromCleanupFailure(guard.ResponseFailure!.Exception);
      if (error is IOException or HttpRequestException or SocketException or WebSocketException or OperationCanceledException)
        return false; // Losing the tail cannot change a received rejection.
      throw new ProviderOperationException(ProviderFailure.InvalidProviderResponse, "invalid update after terminal");
    }
  }

  private static async ValueTask<bool> MoveNextAsync(IAsyncEnumerator<ChatResponseUpdate> stream,
      InferenceStreamProgress progress, ProviderCredentials? credentials, TimeProvider? clock, CancellationToken ct) {
    progress.BeginRead();
    try {
      bool next;
      try {
        next = await stream.MoveNextAsync().ConfigureAwait(false);
      } finally {
        // Consumer work (durable output writes, for example) is not provider silence.
        progress.EndRead();
      }
      progress.Token.ThrowIfCancellationRequested();
      return next;
    } catch (Exception error) when (CanClassify(error, ct)) {
      ct.ThrowIfCancellationRequested();
      if (progress.Token.IsCancellationRequested)
        throw progress.TimeoutFailure();
      throw ProviderOperationException.FromProviderError(error, contextWindow: true, credentials: credentials,
          socketTransport: progress.Transport == "websocket", preStreamHttpStatus: progress.PreStreamHttpStatus, clock: clock);
    }
  }

  private static async ValueTask DisposeAsync(IAsyncEnumerator<ChatResponseUpdate> stream,
      InferenceStreamProgress progress, ProviderCredentials? credentials, CancellationToken ct) {
    try {
      await stream.DisposeAsync().ConfigureAwait(false);
    } catch (ProviderOperationException error) when (!ct.IsCancellationRequested) {
      throw ProviderOperationException.FromCleanupFailure(error);
    } catch (Exception error) when (CanClassify(error, ct)) {
      ct.ThrowIfCancellationRequested();
      if (progress.Token.IsCancellationRequested)
        throw progress.TimeoutFailure(cleanupFailed: true);
      throw ProviderOperationException.FromCleanupFailure(ProviderOperationException.FromProviderError(error,
          contextWindow: true, credentials: credentials, socketTransport: progress.Transport == "websocket"));
    }
  }

  private static bool CanClassify(Exception error, CancellationToken ct) => error is not ProviderOperationException &&
      !(error is OperationCanceledException && ct.IsCancellationRequested) &&
      error is ClientResultException or HttpRequestException or IOException or OperationCanceledException or
          SocketException or WebSocketException or JsonException or FormatException or InvalidOperationException or KeyNotFoundException or ArgumentException or NotSupportedException;
}

#pragma warning restore OPENAI001, MEAI001
