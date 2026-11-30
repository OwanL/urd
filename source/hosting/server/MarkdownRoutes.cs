using System.Text.Json;
using Microsoft.Extensions.Options;
using Urd.Core.MarkdownRendering;
using ServerJsonOptions = Microsoft.AspNetCore.Http.Json.JsonOptions;
using Urd.Core.Sessions;
using static Urd.Server.HttpRouteHelpers;

namespace Urd.Server;

// Adapts page-owned Markdown generations to bounded HTTP reads.
internal static class MarkdownRoutes {
  internal static RouteGroupBuilder MapMarkdown(this IEndpointRouteBuilder app,
      SessionManager sessions, SessionEventHub hub, MessageMarkdownService markdown) {
    ArgumentNullException.ThrowIfNull(app);
    ArgumentNullException.ThrowIfNull(sessions);
    ArgumentNullException.ThrowIfNull(hub);
    ArgumentNullException.ThrowIfNull(markdown);

    RouteGroupBuilder routes = app.MapGroup("/api/events/{streamId:guid}/markdown/{leaseId:guid}");
    routes.AddEndpointFilter<JsonRequestFilter>();
    routes.AddEndpointFilter(HandleRequestAsync);
    routes.MapPost("", (HttpContext http, Guid streamId, Guid leaseId) =>
        OpenAsync(http, sessions, hub, markdown, streamId, leaseId));
    routes.MapGet("/pieces", (HttpContext http, Guid streamId, Guid leaseId,
        [AsParameters] CursorQuery query) => ReadPiecesAsync(http, hub, streamId, leaseId, query));
    routes.MapGet("/pieces/before", (HttpContext http, Guid streamId, Guid leaseId,
        [AsParameters] CursorQuery query) => ReadPiecesBeforeAsync(http, hub, streamId, leaseId, query));
    routes.MapGet("/contexts/{id:int}", (HttpContext http, Guid streamId, Guid leaseId, int id,
        [AsParameters] CursorQuery query) => ReadContextAsync(http, hub, streamId, leaseId, id, query));
    routes.MapGet("/contexts/{id:int}/children/{childIndex:int}", (HttpContext http,
        Guid streamId, Guid leaseId, int id, int childIndex) =>
        LocateChildAsync(http, hub, streamId, leaseId, id, childIndex));
    routes.MapPost("/contexts", (HttpContext http, Guid streamId, Guid leaseId) =>
        ReadContextsAsync(http, hub, streamId, leaseId));
    routes.MapGet("/locate", (HttpContext http, Guid streamId, Guid leaseId,
        [AsParameters] LocateQuery query) => LocateAsync(http, hub, streamId, leaseId, query));
    routes.MapPost("/locate", (HttpContext http, Guid streamId, Guid leaseId) =>
        LocateSourceAsync(http, hub, streamId, leaseId));
    routes.MapGet("/source", (HttpContext http, Guid streamId, Guid leaseId,
        [AsParameters] LocateQuery query) => ReadSourceCursor(http, hub, streamId, leaseId, query));
    routes.MapPost("/release", (HttpContext http, Guid streamId, Guid leaseId) =>
        ReleaseAsync(http, hub, streamId, leaseId));
    return routes;
  }

  internal static ValueTask<object?> HandleRequestAsync(
      EndpointFilterInvocationContext invocation, EndpointFilterDelegate next) =>
      RouteExceptionFilter.HandleAsync(invocation, next,
          RouteExceptionPolicy.MissingKey | RouteExceptionPolicy.StorageAndShutdown, MapMarkdownFailure);

  private static IResult? MapMarkdownFailure(HttpContext http, Exception failure) => failure switch {
    OperationCanceledException when !http.RequestAborted.IsCancellationRequested => GoneOrStopping(http),
    MarkdownPageLeases.DuplicateLeaseIdException or HistoryRevisionConflictException or MarkdownSupersededException =>
        Results.Conflict(),
    MarkdownUnavailableException => GoneOrStopping(http),
    MarkdownCacheFullException or MarkdownQueueFullException => Results.StatusCode(StatusCodes.Status503ServiceUnavailable),
    MarkdownTooLargeException => Results.StatusCode(StatusCodes.Status422UnprocessableEntity),
    _ => null
  };

  private static IResult GoneOrStopping(HttpContext http) => Results.StatusCode(IsApplicationStopping(http)
      ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status410Gone);

  private static async Task<IResult> OpenAsync(HttpContext http, SessionManager sessions,
      SessionEventHub hub, MessageMarkdownService markdown, Guid streamId, Guid leaseId) {
    if (streamId == Guid.Empty || leaseId == Guid.Empty)
      return Results.BadRequest();

    OpenRequest? request = await http.Request.ReadFromJsonAsync<OpenRequest>(http.RequestAborted);
    TranscriptEntryRef? entry = request?.Entry;
    if (request is null || request.SessionId == Guid.Empty || entry is null
        || entry.ExecutionId == Guid.Empty || entry.EntryId == Guid.Empty || entry.HistoryRevision < 0
        || entry.Kind is not (TranscriptEntryKind.User or TranscriptEntryKind.Text)
        || request.InitialWindowSize is <= 0)
      return Results.BadRequest();
    if (!TryGetPage(hub, streamId, out SessionEventPage page))
      return MissingPageResult(http);

    (SessionTranscript transcript, _) = await sessions.GetTranscriptAsync(request.SessionId, http.RequestAborted);
    MessageMarkdownLease lease = await page.MarkdownLeases.OpenAsync(leaseId,
        cancellation => markdown.OpenAsync(transcript, entry, cancellation), http.RequestAborted);
    try {
      http.RequestAborted.ThrowIfCancellationRequested();
      IResult response = request.InitialWindowSize is int size
          ? page.MarkdownLeases.Read(leaseId, current => InitialOpenResponse(http, current, size))
          : Results.Ok(new { manifest = lease.Manifest, source = lease.Source });
      return new OwnedOpenResult(page, leaseId, response);
    } catch {
      page.MarkdownLeases.Release(leaseId);
      throw;
    }
  }

  private static IResult InitialOpenResponse(HttpContext http, MessageMarkdownLease lease, int size) {
    MarkdownRenderCursor location = lease.Locate(lease.Source.AvailableThrough);
    // Match initialFrom in the browser. Size chooses the start, not the page limits.
    int from = Math.Min(Math.Max(0, location.Index - size / 2), Math.Max(0, lease.Manifest.PieceCount - size));
    MarkdownPiecePage first = lease.ReadPieces(location with { Index = from });
    // Preserve string roles for saved source cursors and the byte-accounted numeric page encoding.
    JsonSerializerOptions serverJson = http.RequestServices.GetRequiredService<IOptions<ServerJsonOptions>>()
        .Value.SerializerOptions;
    return RenderJson(new {
      manifest = lease.Manifest,
      source = JsonSerializer.SerializeToElement(lease.Source, serverJson),
      initial = new { location, page = first }
    });
  }

  private static Task<IResult> ReadPiecesAsync(HttpContext http, SessionEventHub hub,
      Guid streamId, Guid leaseId, CursorQuery query) {
    if (!TryReadCursor(streamId, leaseId, query, out MarkdownRenderCursor cursor))
      return Task.FromResult<IResult>(Results.BadRequest());
    if (!TryGetPage(hub, streamId, out SessionEventPage page))
      return Task.FromResult(MissingPageResult(http));

    MarkdownPiecePage result = page.MarkdownLeases.Read(leaseId, lease => lease.ReadPieces(cursor));
    return Task.FromResult<IResult>(RenderJson(result));
  }

  private static Task<IResult> ReadPiecesBeforeAsync(HttpContext http, SessionEventHub hub,
      Guid streamId, Guid leaseId, CursorQuery query) {
    if (!TryReadCursor(streamId, leaseId, query, out MarkdownRenderCursor cursor))
      return Task.FromResult<IResult>(Results.BadRequest());
    if (!TryGetPage(hub, streamId, out SessionEventPage page))
      return Task.FromResult(MissingPageResult(http));

    MarkdownPiecePage result = page.MarkdownLeases.Read(leaseId, lease => lease.ReadPiecesBefore(cursor));
    return Task.FromResult<IResult>(RenderJson(result));
  }

  private static Task<IResult> ReadContextAsync(HttpContext http, SessionEventHub hub,
      Guid streamId, Guid leaseId, int id, CursorQuery query) {
    if (streamId == Guid.Empty || leaseId == Guid.Empty || id < 0
        || !TryReadCursor(query, out MarkdownRenderCursor cursor))
      return Task.FromResult<IResult>(Results.BadRequest());
    if (!TryGetPage(hub, streamId, out SessionEventPage page))
      return Task.FromResult(MissingPageResult(http));

    MarkdownContextPage result = page.MarkdownLeases.Read(leaseId, lease => lease.ReadContext(id, cursor));
    return Task.FromResult<IResult>(RenderJson(result));
  }

  private static Task<IResult> LocateChildAsync(HttpContext http, SessionEventHub hub,
      Guid streamId, Guid leaseId, int contextId, int childIndex) {
    if (streamId == Guid.Empty || leaseId == Guid.Empty || contextId < 0 || childIndex < 0)
      return Task.FromResult<IResult>(Results.BadRequest());
    if (!TryGetPage(hub, streamId, out SessionEventPage page))
      return Task.FromResult(MissingPageResult(http));

    MarkdownRenderCursor cursor = page.MarkdownLeases.Read(leaseId,
        lease => lease.LocateChild(contextId, childIndex));
    return Task.FromResult<IResult>(RenderJson(cursor));
  }

  private static async Task<IResult> ReadContextsAsync(HttpContext http, SessionEventHub hub,
      Guid streamId, Guid leaseId) {
    if (streamId == Guid.Empty || leaseId == Guid.Empty)
      return Results.BadRequest();
    ContextsRequest? request = await http.Request.ReadFromJsonAsync<ContextsRequest>(http.RequestAborted);
    if (request is null || request.Generation == Guid.Empty || request.Index is not int index || index < 0
        || request.Ids is null || request.Ids.Length > 256)
      return Results.BadRequest();
    if (!TryGetPage(hub, streamId, out SessionEventPage page))
      return MissingPageResult(http);

    var cursor = new MarkdownRenderCursor(request.Generation, index);
    MarkdownContextDescriptorPage result = page.MarkdownLeases.Read(leaseId, lease =>
        lease.ReadContexts(request.Ids, cursor));
    return RenderJson(result);
  }

  private static Task<IResult> LocateAsync(HttpContext http, SessionEventHub hub,
      Guid streamId, Guid leaseId, LocateQuery query) {
    if (streamId == Guid.Empty || leaseId == Guid.Empty || query.SourceUtf8Offset is null
        || query.SourceUtf8Offset < 0)
      return Task.FromResult<IResult>(Results.BadRequest());
    if (!TryGetPage(hub, streamId, out SessionEventPage page))
      return Task.FromResult(MissingPageResult(http));

    MarkdownRenderCursor cursor = page.MarkdownLeases.Read(leaseId,
        lease => lease.Locate(query.SourceUtf8Offset.Value));
    return Task.FromResult<IResult>(RenderJson(cursor));
  }

  private static async Task<IResult> LocateSourceAsync(HttpContext http, SessionEventHub hub,
      Guid streamId, Guid leaseId) {
    if (streamId == Guid.Empty || leaseId == Guid.Empty)
      return Results.BadRequest();
    MessageContentCursor? cursor = await http.Request.ReadFromJsonAsync<MessageContentCursor>(http.RequestAborted);
    if (cursor is null)
      return Results.BadRequest();
    if (!TryGetPage(hub, streamId, out SessionEventPage page))
      return MissingPageResult(http);
    return RenderJson(page.MarkdownLeases.Read(leaseId, lease => lease.Locate(cursor)));
  }

  private static IResult ReadSourceCursor(HttpContext http, SessionEventHub hub,
      Guid streamId, Guid leaseId, LocateQuery query) {
    if (streamId == Guid.Empty || leaseId == Guid.Empty || query.SourceUtf8Offset is null
        || query.SourceUtf8Offset < 0)
      return Results.BadRequest();
    if (!TryGetPage(hub, streamId, out SessionEventPage page))
      return MissingPageResult(http);
    // Persisted source identity uses the normal session wire contract, including role strings.
    return Results.Ok(page.MarkdownLeases.Read(leaseId,
        lease => lease.SourceCursor(query.SourceUtf8Offset.Value)));
  }

  private static async Task<IResult> ReleaseAsync(HttpContext http, SessionEventHub hub,
      Guid streamId, Guid leaseId) {
    if (streamId == Guid.Empty || leaseId == Guid.Empty)
      return Results.BadRequest();
    await HttpJson.RequireEmptyAsync(http.Request, http.RequestAborted);
    if (TryGetPage(hub, streamId, out SessionEventPage page))
      page.MarkdownLeases.Release(leaseId);
    return Results.NoContent();
  }

  private static bool TryReadCursor(Guid streamId, Guid leaseId, CursorQuery query,
      out MarkdownRenderCursor cursor) {
    cursor = default;
    return streamId != Guid.Empty && leaseId != Guid.Empty && TryReadCursor(query, out cursor);
  }

  private static bool TryReadCursor(CursorQuery query, out MarkdownRenderCursor cursor) {
    if (query.Generation is not Guid generation || generation == Guid.Empty
        || query.Index is not int index || index < 0) {
      cursor = default;
      return false;
    }

    cursor = new(generation, index);
    return true;
  }

  private static bool TryGetPage(SessionEventHub hub, Guid streamId, out SessionEventPage page) {
    if (streamId != Guid.Empty && hub.TryGet(streamId, out page!) && !page.IsClosed)
      return true;
    page = null!;
    return false;
  }

  private static IResult RenderJson<T>(T value) => Results.Json(value, options: MarkdownRenderJson.Options);

  private static IResult MissingPageResult(HttpContext http) => IsApplicationStopping(http)
      ? Results.StatusCode(StatusCodes.Status503ServiceUnavailable) : Results.NotFound();

  private sealed class OwnedOpenResult(SessionEventPage page, Guid leaseId, IResult response) : IResult {
    public async Task ExecuteAsync(HttpContext httpContext) {
      try {
        await response.ExecuteAsync(httpContext);
        httpContext.RequestAborted.ThrowIfCancellationRequested();
      } catch {
        page.MarkdownLeases.Release(leaseId);
        throw;
      }
    }
  }

  private sealed record CursorQuery(Guid? Generation, int? Index);
  private sealed record LocateQuery(int? SourceUtf8Offset);
  private sealed record OpenRequest(Guid SessionId, TranscriptEntryRef? Entry, int? InitialWindowSize = null);
  private sealed record ContextsRequest(Guid Generation, int? Index, int[]? Ids);
}
