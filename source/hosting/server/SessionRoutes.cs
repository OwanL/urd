using System.Text.Json;
using System.Text.Json.Serialization;
using Urd.Core.Execution;
using Urd.Core.Compaction;
using Urd.Core.Sessions;
using Urd.Core.Preferences;
using static Urd.Server.HttpRouteHelpers;

namespace Urd.Server;

// Binds session HTTP operations to Core without owning admission or execution policy.
internal static class SessionRoutes {
  internal static RouteGroupBuilder MapSessions(this IEndpointRouteBuilder app, SessionManager sessions) {
    ArgumentNullException.ThrowIfNull(app);
    ArgumentNullException.ThrowIfNull(sessions);
    RouteGroupBuilder routes = app.MapGroup("/api/sessions");
    routes.AddEndpointFilter<JsonRequestFilter>();
    routes.AddRouteExceptionFilter(RouteExceptionPolicy.MissingKey | RouteExceptionPolicy.StorageAndShutdown,
        (_, failure) => failure switch {
          UserMessageConflictException or HistoryRevisionConflictException => Results.Conflict(),
          InvalidSubmissionException => Results.BadRequest(),
          LinkedDirectoryException => Results.BadRequest(new { error = failure.Message }),
          _ => null
        });
    routes.MapGet("", (Delegate)((HttpContext http) => ListAsync(http, sessions)));
    routes.MapPost("", (Delegate)((HttpContext http) => CreateAsync(http, sessions)));
    routes.MapPut("/{sessionId}/preparation", (HttpContext http, Guid sessionId) => PrepareAsync(http, sessions, sessionId));
    routes.MapGet("/{sessionId}/preparation", (HttpContext http, Guid sessionId) => ReadPreparationAsync(http, sessions, sessionId));
    routes.MapPost("/{sessionId}/close", (HttpContext http, Guid sessionId) => CloseAsync(http, sessions, sessionId));
    routes.MapGet("/{sessionId}/prompt-queue", (HttpContext http, Guid sessionId) =>
        WithSessionAsync(http, sessions, sessionId, async session =>
            Results.Ok(await session.ReadPromptQueueAsync(http.RequestAborted))));
    routes.MapPost("/{sessionId}/prompt-queue", (HttpContext http, Guid sessionId) =>
        SubmitAsync(http, sessions, sessionId, queue: true))
        .WithMetadata(RouteExceptionFilter.ExplicitBadRequests.Instance);
    routes.MapDelete("/{sessionId}/prompt-queue", (HttpContext http, Guid sessionId) =>
        ClearPromptQueueAsync(http, sessions, sessionId, null));
    routes.MapGet("/{sessionId}/prompt-queue/{submissionId}", (HttpContext http, Guid sessionId, Guid submissionId) =>
        ReadPromptQueueReceiptAsync(http, sessions, sessionId, submissionId));
    routes.MapDelete("/{sessionId}/prompt-queue/{submissionId}", (HttpContext http, Guid sessionId, Guid submissionId) =>
        ClearPromptQueueAsync(http, sessions, sessionId, submissionId));
    routes.MapPost("/{sessionId}/message-submissions", (HttpContext http, Guid sessionId) =>
        SubmitAsync(http, sessions, sessionId, queue: false))
        .WithMetadata(RouteExceptionFilter.ExplicitBadRequests.Instance);
    routes.MapGet("/{sessionId}/message-submissions/{submissionId}", (HttpContext http, Guid sessionId, Guid submissionId) =>
        ReadReceiptAsync(http, sessions, sessionId, submissionId));
    routes.MapGet("/{sessionId}/message-submissions/{submissionId}/presentation", (HttpContext http, Guid sessionId, Guid submissionId) =>
        ReadPresentationAsync(http, sessions, sessionId, submissionId));
    routes.MapPost("/{sessionId}/continuations", (HttpContext http, Guid sessionId) =>
        ContinueAsync(http, sessions, sessionId));
    routes.MapGet("/{sessionId}/continuations/{operationId}", (HttpContext http, Guid sessionId, Guid operationId) =>
        ReadContinuationReceiptAsync(http, sessions, sessionId, operationId));
    routes.MapPost("/{sessionId}/executions/{executionId}/pending-inputs/{submissionId}/remove",
        (HttpContext http, Guid sessionId, Guid executionId, Guid submissionId) =>
            RemovePendingInputAsync(http, sessions, sessionId, executionId, submissionId));
    routes.MapPost("/{sessionId}/message-edits", (HttpContext http, Guid sessionId) =>
        EditAsync(http, sessions, sessionId));
    routes.MapPost("/{sessionId}/working-directory", (HttpContext http, Guid sessionId) =>
        SetWorkingDirectoryAsync(http, sessions, sessionId));
    routes.MapGet("/{sessionId}/message-edits/{operationId}", (HttpContext http, Guid sessionId, Guid operationId) =>
        WithSessionAsync(http, sessions, sessionId, async session => {
          MessageEditReceipt? receipt = await session.ReadMessageEditReceiptAsync(operationId, http.RequestAborted);
          return JsonNullOrOk(receipt);
        }));
    routes.MapPost("/{sessionId}/executions/{executionId}/stop", (HttpContext http, Guid sessionId, Guid executionId) =>
        StopAsync(http, sessions, sessionId, executionId));
    routes.MapPost("/{sessionId}/compactions", (HttpContext http, Guid sessionId) => CompactAsync(http, sessions, sessionId));
    routes.MapDelete("/{sessionId}/compactions/operations/{operationId}", (HttpContext http, Guid sessionId, Guid operationId) =>
        CancelQueuedCompactionAsync(http, sessions, sessionId, operationId));
    routes.MapGet("/{sessionId}/compactions/operations/{operationId}", (HttpContext http, Guid sessionId, Guid operationId) =>
        WithSessionAsync(http, sessions, sessionId, async session => {
          CompactionReceipt? receipt = await session.ReadCompactionReceiptAsync(operationId, http.RequestAborted);
          return JsonNullOrOk(receipt);
        }));
    routes.MapGet("/{sessionId}/snapshot", (HttpContext http, Guid sessionId) =>
        WithSessionAsync(http, sessions, sessionId, async session =>
            Results.Ok(await session.ReadSnapshotAsync(http.RequestAborted))));
    routes.MapGet("/{sessionId}/agent-time", (HttpContext http, Guid sessionId) =>
        WithSessionAsync(http, sessions, sessionId, async session =>
            JsonNullOrOk(await sessions.ReadAgentTimeAsync(session, http.RequestAborted))));
    routes.MapGet("/{sessionId}/subagent-providers", (HttpContext http, Guid sessionId) =>
        WithSessionAsync(http, sessions, sessionId, session =>
            Task.FromResult(Results.Ok(new SubagentProvidersRequest(session.ReadSubagentProviders())))));
    routes.MapPost("/{sessionId}/subagent-providers", (HttpContext http, Guid sessionId) =>
        WithSessionAsync(http, sessions, sessionId, async session => {
          SubagentProvidersRequest? request = await http.Request.ReadFromJsonAsync<SubagentProvidersRequest>(http.RequestAborted);
          return request is null ? Results.BadRequest()
              : Results.Ok(new SubagentProvidersRequest(await sessions.SetSubagentProvidersAsync(session.Id,
                  request.ConnectionIds, http.RequestAborted)));
        }));
    routes.MapGet("/{sessionId}/not-sent", (HttpContext http, Guid sessionId) =>
        WithSessionAsync(http, sessions, sessionId, async session => {
          string? cursor = http.Request.Query.TryGetValue("cursor", out var supplied) ? supplied.ToString() : null;
          return Results.Ok(await session.ReadNotSentInputsAsync(cursor, http.RequestAborted));
        }));
    routes.MapSessionUserImageRoutes(sessions);
    routes.MapSessionSnoozeRoutes(sessions);
    routes.MapSessionOperationRoutes(sessions);
    routes.MapSessionTranscriptRoutes(sessions);
    routes.MapSessionActivityRoutes(sessions);
    routes.MapSessionPrepassRoutes(sessions);
    routes.MapSessionUserQuestionRoutes(sessions);
    routes.MapSubagentRoutes(sessions);
    return routes;
  }

  private static async Task<IResult> ListAsync(HttpContext http, SessionManager sessions) {
    // Preserve a supplied empty cursor so Core can reject it rather than treating it as absent.
    string? cursor = http.Request.Query.TryGetValue("cursor", out var supplied) ? supplied.ToString() : null;
    try {
      return Results.Ok(await sessions.ListPrimaryIdsAsync(cursor, http.RequestAborted));
    } catch (InvalidOperationException) when (IsApplicationStopping(http)) {
      return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
    }
  }

  private static async Task<IResult> CreateAsync(HttpContext http, SessionManager sessions) {
    await HttpJson.RequireEmptyAsync(http.Request, http.RequestAborted);

    PrimarySession session;
    try {
      // Once Core is called, disconnecting does not cancel creation.
      session = await sessions.CreatePrimaryAsync();
    } catch (InvalidOperationException) when (IsApplicationStopping(http)) {
      return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
    }

    return Results.Created($"/api/sessions/{session.Id:D}/snapshot", new { sessionId = session.Id });
  }

  private static async Task<IResult> PrepareAsync(HttpContext http, SessionManager sessions, Guid sessionId) {
    if (sessionId == Guid.Empty)
      return Results.BadRequest();
    // The other session PUT uploads raw image bytes; JSON rules apply to this route only.
    if (!HttpJson.TryPrepare(http.Request))
      return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
    PreparationRequest? request = await http.Request.ReadFromJsonAsync<PreparationRequest>(http.RequestAborted);
    if (request is null)
      return Results.BadRequest();

    // Disconnecting cannot undo a committed preparation; the same ID can be looked up or retried.
    return PreparationResult(sessionId,
        await sessions.PreparePrimaryAsync(sessionId, request.WorkingDirectory, request.ConnectionIds));
  }

  private static async Task<IResult> ReadPreparationAsync(HttpContext http, SessionManager sessions, Guid sessionId) =>
      sessionId == Guid.Empty ? Results.BadRequest()
          : PreparationResult(sessionId, await sessions.ReadPreparationAsync(sessionId, http.RequestAborted));

  private static IResult PreparationResult(Guid sessionId, SessionPreparationStatus? status) => status switch {
    SessionPreparationStatus.Prepared or SessionPreparationStatus.Visible => Results.Ok(new { sessionId, status }),
    SessionPreparationStatus.Closed => Results.StatusCode(StatusCodes.Status410Gone),
    SessionPreparationStatus.Conflict => Results.Conflict(),
    null => Results.NotFound(),
    _ => throw new InvalidOperationException("Unknown session preparation status.")
  };

  private static async Task<IResult> CloseAsync(HttpContext http, SessionManager sessions, Guid sessionId) {
    if (sessionId == Guid.Empty)
      return Results.BadRequest();
    await HttpJson.RequireEmptyAsync(http.Request, http.RequestAborted);

    SessionCloseStatus closed = await sessions.ClosePrimaryAsync(sessionId, http.RequestAborted);
    if (closed == SessionCloseStatus.Closed) {
      var (day, count) = sessions.ReadClosedToday();
      http.Response.Headers["X-Urd-Closed-Day"] = day;
      http.Response.Headers["X-Urd-Closed-Today"] = count.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }
    return closed switch {
      SessionCloseStatus.Closed => Results.NoContent(),
      SessionCloseStatus.Busy => Results.Conflict(),
      SessionCloseStatus.NotFound => Results.NotFound(),
      _ => throw new InvalidOperationException("Unknown session close status.")
    };
  }

  private static async Task<IResult> SubmitAsync(HttpContext http, SessionManager sessions, Guid sessionId, bool queue) {
    UserMessageSubmission? submission;
    try {
      submission = await http.Request.ReadFromJsonAsync<UserMessageSubmission>(http.RequestAborted);
    } catch (Exception failure) when (failure is JsonException or ArgumentException) {
      return Results.BadRequest();
    }
    if (submission is null || submission.SubmissionId == Guid.Empty || submission.ExpectedHistoryRevision < 0
        || submission.Text is null)
      return Results.BadRequest();

    // Core retains the decision; only explicit validation errors prove no receipt was saved.
    return await WithSessionAsync(http, sessions, sessionId, async session => queue
        ? Results.Ok(await session.QueuePromptAsync(submission))
        : Results.Ok(await session.SubmitUserMessageAsync(submission)));
  }

  private static Task<IResult> ReadPromptQueueReceiptAsync(
      HttpContext http, SessionManager sessions, Guid sessionId, Guid submissionId) {
    if (submissionId == Guid.Empty)
      return Task.FromResult<IResult>(Results.BadRequest());

    return WithSessionAsync(http, sessions, sessionId, async session => {
      var receipt = await session.ReadPromptQueueReceiptAsync(submissionId, http.RequestAborted);
      return receipt is null ? Results.NotFound() : Results.Ok(receipt);
    });
  }

  private static async Task<IResult> ClearPromptQueueAsync(
      HttpContext http, SessionManager sessions, Guid sessionId, Guid? submissionId) {
    if (submissionId == Guid.Empty)
      return Results.BadRequest();
    return await WithSessionAsync(http, sessions, sessionId, async session => {
      await session.ClearPromptQueueAsync(submissionId);
      return Results.NoContent();
    });
  }

  private static async Task<IResult> ContinueAsync(HttpContext http, SessionManager sessions, Guid sessionId) {
    ContinuationSubmission? submission = await http.Request.ReadFromJsonAsync<ContinuationSubmission>(http.RequestAborted);
    if (submission is null)
      return Results.BadRequest();

    return await WithSessionAsync(http, sessions, sessionId, async session => {
      ContinuationReceipt? receipt = await session.ContinueAsync(submission);
      return receipt is null ? Results.Conflict() : Results.Ok(receipt);
    });
  }

  private static Task<IResult> ReadContinuationReceiptAsync(
      HttpContext http, SessionManager sessions, Guid sessionId, Guid operationId) {
    if (operationId == Guid.Empty)
      return Task.FromResult<IResult>(Results.BadRequest());

    return WithSessionAsync(http, sessions, sessionId, async session => {
      ContinuationReceipt? receipt = await session.ReadContinuationReceiptAsync(operationId, http.RequestAborted);
      return JsonNullOrOk(receipt);
    });
  }

  private static async Task<IResult> RemovePendingInputAsync(HttpContext http, SessionManager sessions,
      Guid sessionId, Guid executionId, Guid submissionId) {
    if (executionId == Guid.Empty || submissionId == Guid.Empty)
      return Results.BadRequest();
    await HttpJson.RequireEmptyAsync(http.Request, http.RequestAborted);

    return await WithSessionAsync(http, sessions, sessionId, async session =>
        Results.Ok(await session.RemovePendingInputAsync(executionId, submissionId)));
  }

  private static async Task<IResult> EditAsync(HttpContext http, SessionManager sessions, Guid sessionId) {
    MessageEditSubmission? submission = await http.Request.ReadFromJsonAsync<MessageEditSubmission>(http.RequestAborted);
    if (submission is null)
      return Results.BadRequest();
    return await WithSessionAsync(http, sessions, sessionId, async session => {
      // Core owns Stop, settlement and replacement even if this browser disconnects.
      return Results.Ok(await session.EditUserMessageAsync(submission));
    });
  }

  private static async Task<IResult> SetWorkingDirectoryAsync(HttpContext http, SessionManager sessions, Guid sessionId) {
    WorkingDirectoryRequest? request = await http.Request.ReadFromJsonAsync<WorkingDirectoryRequest>(http.RequestAborted);
    if (request?.WorkingDirectory is null)
      return Results.BadRequest();

    return await WithSessionAsync(http, sessions, sessionId, async session => {
      // Request cancellation no longer owns the admitted durable mutation.
      string? workingDirectory = await session.TryChangeWorkingDirectoryAsync(request.WorkingDirectory);
      return workingDirectory is null ? Results.Conflict() : Results.Ok(new { workingDirectory });
    });
  }

  private static async Task<IResult> CompactAsync(HttpContext http, SessionManager sessions, Guid sessionId) {
    ManualCompactionRequest? submission = await http.Request.ReadFromJsonAsync<ManualCompactionRequest>(http.RequestAborted);
    if (submission is null)
      return Results.BadRequest();
    return await WithSessionAsync(http, sessions, sessionId, async session => {
      CompactionReceipt? receipt = await session.CompactAsync(submission);
      return receipt is null ? Results.Conflict() : Results.Ok(receipt);
    });
  }

  private static async Task<IResult> CancelQueuedCompactionAsync(
      HttpContext http, SessionManager sessions, Guid sessionId, Guid operationId) {
    if (operationId == Guid.Empty)
      return Results.BadRequest();
    await HttpJson.RequireEmptyAsync(http.Request, http.RequestAborted);
    return await WithSessionAsync(http, sessions, sessionId, async session => {
      CompactionReceipt? receipt = await session.CancelQueuedCompactionAsync(operationId);
      return receipt is null ? Results.Conflict() : Results.Ok(receipt);
    });
  }

  private static async Task<IResult> StopAsync(HttpContext http, SessionManager sessions, Guid sessionId, Guid executionId) {
    if (executionId == Guid.Empty)
      return Results.BadRequest();

    StopRequest? request = await http.Request.ReadFromJsonAsync<StopRequest>(http.RequestAborted);
    if (request?.ExpectedAction is not { } expectedAction || request.ExpectedResumeOperationId == Guid.Empty
        || request.ExpectedInterruptId == Guid.Empty
        || (request.ExpectedResumeOperationId is not null && expectedAction != StopAction.Interrupt)
        || (request.ExpectedInterruptId is not null && expectedAction != StopAction.EndPaused))
      return Results.BadRequest();

    return await WithSessionAsync(http, sessions, sessionId, async session => {
      // Disconnecting cannot undo admitted Stop intent; cleanup remains owned by Core.
      StopReceipt receipt = await session.RequestStopAsync(executionId, expectedAction, request.ExpectedResumeOperationId,
          request.ExpectedInterruptId);
      return receipt.Status switch {
        StopStatus.Requested or StopStatus.Settled => Results.Ok(receipt),
        StopStatus.NotFound => Results.NotFound(),
        StopStatus.Unavailable or StopStatus.Stale => Results.Conflict(receipt),
        _ => throw new InvalidOperationException("Unknown Stop status.")
      };
    });
  }

  private static Task<IResult> ReadReceiptAsync(
      HttpContext http, SessionManager sessions, Guid sessionId, Guid submissionId) {
    if (submissionId == Guid.Empty)
      return Task.FromResult<IResult>(Results.BadRequest());

    return WithSessionAsync(http, sessions, sessionId, async session => {
      UserMessageReceipt? receipt = await session.ReadUserMessageReceiptAsync(submissionId, http.RequestAborted);
      return JsonNullOrOk(receipt);
    });
  }

  private static Task<IResult> ReadPresentationAsync(
      HttpContext http, SessionManager sessions, Guid sessionId, Guid submissionId) {
    if (submissionId == Guid.Empty)
      return Task.FromResult<IResult>(Results.BadRequest());
    return WithSessionAsync(http, sessions, sessionId, async session => {
      UserMessagePresentation? presentation = await session.ReadUserMessagePresentationAsync(submissionId, http.RequestAborted);
      return presentation is null ? Results.NotFound() : Results.Json(presentation, TranscriptFrame.Json);
    });
  }

  internal static async Task<IResult> WithSessionAsync(HttpContext http, SessionManager sessions,
      Guid sessionId, Func<PrimarySession, Task<IResult>> operation) {
    if (sessionId == Guid.Empty)
      return Results.BadRequest();

    PrimarySession? session = await sessions.FindPrimaryAsync(sessionId, http.RequestAborted);
    return session is null ? Results.NotFound() : await operation(session);
  }

  private sealed record PreparationRequest([property: JsonRequired] string? WorkingDirectory,
      [property: JsonRequired] IReadOnlyList<Guid>? ConnectionIds);
  private sealed record StopRequest(StopAction? ExpectedAction, Guid? ExpectedResumeOperationId = null, Guid? ExpectedInterruptId = null);
  private sealed record WorkingDirectoryRequest(string? WorkingDirectory);
  private sealed record SubagentProvidersRequest([property: JsonRequired] IReadOnlyList<Guid>? ConnectionIds);
}
