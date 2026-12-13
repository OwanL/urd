using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Urd.Core.Providers;
using Urd.Core.Tools;
using Urd.Core.Usage;

namespace Urd.Core.Execution;

// The run owns all tasks. Auxiliary histories are local to each invocation, so title
// and pruning can run concurrently with the main exchange and each other.
internal sealed class SessionLoop(SessionExecutionRecorder parent,
    Func<ProviderConnection, LlmApi?, IChatClient> createChatClient, IReadOnlyList<AgentTool> tools,
    string? workingDirectory) {
  internal SessionLoop(SessionExecutionRecorder parent, Func<ProviderConnection, IChatClient> createChatClient,
      IReadOnlyList<AgentTool> tools, string? workingDirectory)
      : this(parent, (connection, _) => createChatClient(connection), tools, workingDirectory) { }

  // Replacement and overflow retries return the whole winning attempt, never just a new response.
  internal readonly record struct Attempt(LlmRequestResult Result, IReadOnlyList<AIFunctionDeclaration> Offered,
      ContextStamp? Stamp = null, OutputRecovery? Replacement = null, ToolDraftBuffer? Drafts = null);

  internal Task<ExecutionOutcome> RunMainAsync(SessionExecution execution, LlmRequest request, bool recovering) =>
      RunTurnAsync(execution.ExchangeAsync(request, recovering), execution, null);

  private async Task<ExecutionOutcome> RunTurnAsync(Task<Attempt> exchange, SessionExecution? main, AuxiliaryTurn? auxiliary) {
    Attempt attempt;
    try {
      attempt = await exchange;
      bool accepted = main is not null
          ? await main.SaveResponseAsync(attempt)
          : await RequireAcceptedAsync(auxiliary!.Recorder.CompleteRequestAsync(attempt.Result), auxiliary.Cancellation);
      if (!accepted)
        return ExecutionOutcome.Cancelled;
      if (attempt.Result.Outcome != ExecutionOutcome.Completed)
        return attempt.Result.Outcome;
    } finally {
      main?.RetireDrafts();
    }

    if (main is not null)
      return await main.DispatchAsync(attempt);
    await AppendAndDispatchAsync(auxiliary!, attempt);
    return ExecutionOutcome.Completed;
  }

  private sealed record AuxiliaryTurn(AuxiliaryConversationRecorder Recorder, List<ChatMessage> Messages,
      AgentTool[] Allowed, LlmSelection Selection, CancellationToken Cancellation) {
    internal StringBuilder Text { get; } = new();
    internal string? Answer { get; set; }
    internal Exception? Failure { get; set; }
  }

  // Runs one auxiliary conversation and returns its accepted final answer. validateResult
  // returns null for an accepted answer or corrective user input; one corrected final
  // answer is permitted (tool turns are not counted), a second rejected one throws.
  internal async Task<string> RunAsync(string purpose, AuxiliaryModelResolution model,
      IReadOnlyList<ChatMessage> input, Func<string, string?>? validateResult, CancellationToken cancellation) {
    try {
      return await RunCoreAsync(purpose, model, input, validateResult, cancellation);
    } catch (AuxiliaryExecutionException failure) {
      await parent.ReportAuxiliaryFailureAsync(failure);
      throw;
    }
  }

  private async Task<string> RunCoreAsync(string purpose, AuxiliaryModelResolution model,
      IReadOnlyList<ChatMessage> input, Func<string, string?>? validateResult, CancellationToken cancellation) {
    ArgumentException.ThrowIfNullOrWhiteSpace(purpose);
    ArgumentNullException.ThrowIfNull(model);
    ArgumentNullException.ThrowIfNull(input);
    LlmSelection selection = model.Selection;
    selection.Validate();
    cancellation.ThrowIfCancellationRequested();

    // Auxiliary runs admit exactly read and bash, foreground only. Definitions must stay
    // identical to ToolInvoker's expectation, so capability filtering keeps full declarations.
    AgentTool[] allowed = [.. tools.Where(tool => tool.Name is "read" or "bash")
        .Select(tool => FileToolVariants.For(tool, selection.Family))];
    AIFunctionDeclaration[] offered = [.. allowed.Select(AgentToolDeclaration.Create)];
    List<ChatMessage> messages = [.. input]; // Isolated copy; the caller's history is never mutated.
    AuxiliaryConversationRecorder recorder = await CreateConversationAsync(purpose, model, messages, offered, cancellation);
    IChatClient client = createChatClient(selection.Connection, selection.ModelApi); // Borrowed; disposal stays with its owner.
    int answers = 0;
    string? answer = null;
    while (answer is null) {
      cancellation.ThrowIfCancellationRequested();
      var turn = new AuxiliaryTurn(recorder, messages, allowed, selection, cancellation);
      await RunTurnAsync(ExchangeAsync(turn, client, purpose, offered), null, turn);
      if (turn.Failure is { } failure) {
        if (failure is not OperationCanceledException)
          cancellation.ThrowIfCancellationRequested();
        ExceptionDispatchInfo.Throw(failure);
      }
      if (turn.Answer is not { } candidate)
        continue;
      string? correction = validateResult?.Invoke(candidate);
      if (correction is null) {
        answer = candidate;
        continue;
      }
      if (answers++ != 0)
        throw new InvalidDataException("The auxiliary response failed validation after its one correction.");
      messages.Add(new(ChatRole.User, correction));
    }
    return answer;
  }

  private async Task AppendAndDispatchAsync(AuxiliaryTurn turn, Attempt attempt) {
    ChatMessage? assistant = ProjectAssistantMessage(attempt.Result, turn.Text);
    if (assistant is not null)
      turn.Messages.Add(assistant);
    if (attempt.Result.ToolCalls is not { Count: > 0 } calls) {
      turn.Answer = turn.Text.ToString();
      return;
    }
    Guid requestId = attempt.Result.RequestId;
    var results = new List<AIContent>(calls.Count);
    foreach (LlmToolCall call in calls) {
      await RequireAcceptedAsync(turn.Recorder.TryStartToolAsync(requestId, call.CallId), turn.Cancellation);
      LlmToolResult result = await InvokeToolAsync(requestId, call, turn.Allowed, attempt.Offered, turn.Selection, turn.Cancellation);
      await RequireAcceptedAsync(turn.Recorder.CompleteToolAsync(requestId, result), turn.Cancellation);
      results.Add(ProjectResult(result));
      if (result.Outcome == ExecutionOutcome.Cancelled)
        turn.Cancellation.ThrowIfCancellationRequested();
    }
    turn.Messages.Add(new(ChatRole.Tool, results));
  }

  // A scoped durable conversation freezes this run's purpose, selection, input and definitions.
  private async Task<AuxiliaryConversationRecorder> CreateConversationAsync(string purpose, AuxiliaryModelResolution model,
      IReadOnlyList<ChatMessage> input, IReadOnlyList<AIFunctionDeclaration> offered, CancellationToken cancellation) {
    AuxiliaryConversationRecorder? recorder;
    try {
      recorder = await parent.CreateConversationAsync(Guid.NewGuid(), purpose, model, input, offered);
    } catch (ArgumentException) {
      throw; // Caller-invalid input, not a recording fault.
    } catch (Exception failure) {
      throw new AuxiliaryExecutionException("Creating the auxiliary conversation failed.", failure);
    }
    if (recorder is not null)
      return recorder;
    cancellation.ThrowIfCancellationRequested();
    throw new AuxiliaryExecutionException("The auxiliary conversation could not be created.");
  }

  private async Task<Attempt> ExchangeAsync(AuxiliaryTurn turn, IChatClient client, string purpose,
      IReadOnlyList<AIFunctionDeclaration> offered) {
    var (recorder, messages, _, selection, cancellation) = turn;
    Guid requestId = Guid.NewGuid();
    await RequireAcceptedAsync(recorder.StartRequestAsync(requestId), cancellation);
    ChatOptions options = selection.CreateChatOptions();
    options.Tools = [.. offered];
    (options.AdditionalProperties ??= new())[UsageContext.PropertyName] =
        new UsageContext(parent.Identity.SessionId, parent.Identity.ExecutionId, purpose) {
          WaitForResume = parent.WaitForResumeAsync
        };
    IReadOnlyList<ChatMessage> adapted = LlmMessageProjection.AdaptForModel(messages, selection.SupportsImages);
    LlmResponseRunner.Result response;
    try {
      response = await LlmResponseRunner.RunAsync(client, adapted, options, requestId,
          async chunk => {
            turn.Text.Append(chunk.Text);
            await RequireAcceptedAsync(recorder.RecordOutputAsync(chunk), cancellation);
            // Preview capture is advisory; a parent with no active prepass work stays benign.
            await parent.RecordPrepassPreviewAsync(purpose, output: chunk.Text);
          },
          (callId, name) => RequireAcceptedAsync(recorder.RecordToolCallAsync(requestId, callId, name), cancellation),
          async () => {
            await RequireAcceptedAsync(recorder.RetractResponseAsync(requestId), cancellation);
            turn.Text.Clear();
          },
          cancellation,
          chunk => parent.RecordPrepassPreviewAsync(purpose, reasoning: chunk.Text));
    } catch (AggregateException cleanup) {
      throw new AuxiliaryExecutionException("The auxiliary request could not be cleaned up.", cleanup);
    }

    if (response.Failure is not { } failure)
      return new(new(requestId, ExecutionOutcome.Completed, ToolCalls: response.ToolCalls,
          ProviderResponse: response.ProviderResponse, Usage: response.Usage), offered);
    if (failure is AuxiliaryExecutionException)
      ExceptionDispatchInfo.Throw(failure);
    turn.Failure = failure;
    ExecutionOutcome outcome = cancellation.IsCancellationRequested ? ExecutionOutcome.Cancelled : ExecutionOutcome.Failed;
    return new(new(requestId, outcome, Error: outcome == ExecutionOutcome.Failed ? failure.Message : null,
        Failure: (failure as ProviderOperationException)?.Failure), offered);
  }

  // Ordinary invocation errors become tool feedback; only cleanup loss is fatal.
  private async Task<LlmToolResult> InvokeToolAsync(Guid requestId, LlmToolCall call, AgentTool[] allowed,
      IReadOnlyList<AIFunctionDeclaration> offered, LlmSelection selection, CancellationToken cancellation) {
    try {
      return await ToolInvoker.InvokeAsync(requestId, call, allowed, offered, workingDirectory,
          selection.SupportsImages, background: false, parent.IsInterrupted, cancellation)
          ?? throw new OperationCanceledException(cancellation);
    } catch (ToolCleanupException cleanup) {
      throw new AuxiliaryExecutionException("The auxiliary tool could not be cleaned up.", cleanup);
    }
  }

  // Native provider context replays as itself; portable responses project text and calls.
  private static ChatMessage? ProjectAssistantMessage(LlmRequestResult response, StringBuilder text) {
    if (response.ProviderResponse is { } providerResponse)
      return LlmProviderContext.Restore(providerResponse);

    var contents = new List<AIContent>();
    if (text.Length != 0)
      contents.Add(new TextContent(text.ToString()));
    contents.AddRange((response.ToolCalls ?? []).Select(call => new FunctionCallContent(call.CallId, call.Name,
        JsonSerializer.Deserialize<Dictionary<string, object?>>(call.Arguments.GetRawText())!)));
    return contents.Count == 0 ? null : new(ChatRole.Assistant, contents);
  }

  // Model-visible results carry text and images; inspection-only details never reach the model.
  private static FunctionResultContent ProjectResult(LlmToolResult result) {
    ToolOutput output = result.Output;
    object content = output.Images is { Count: > 0 }
        ? (AIContent[])[new TextContent(output.Text), .. output.Images]
        : output.Text;
    return new(result.CallId, content);
  }

  // A save exception, or a rejection while the run is not stopping, is a fatal auxiliary fault.
  private static async Task<bool> RequireAcceptedAsync(Task<bool> save, CancellationToken cancellation) {
    bool saved;
    try {
      saved = await save;
    } catch (OperationCanceledException) when (cancellation.IsCancellationRequested) {
      throw;
    } catch (Exception failure) {
      throw new AuxiliaryExecutionException("Saving auxiliary conversation progress failed.", failure);
    }
    if (saved)
      return true;
    cancellation.ThrowIfCancellationRequested();
    throw new AuxiliaryExecutionException("The auxiliary conversation no longer accepts its caller's recording.");
  }
}

#pragma warning disable S3871 // Owned fatal auxiliary fault, not a public exception contract.
// Recording, cleanup or authority loss that must fence its caller instead of becoming
// model feedback or a selection fallback.
internal sealed class AuxiliaryExecutionException(string message, Exception? innerException = null)
    : Exception(message, innerException);
#pragma warning restore S3871
