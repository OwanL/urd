using System.Buffers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.Options;
using Urd.Core.Sessions;

namespace Urd.Server;

// Streams bounded session notices without moving writes or request ownership into Core.
internal static class EventRoutes {
  internal static RouteGroupBuilder MapEvents(this IEndpointRouteBuilder app,
      SessionManager sessions, SessionEventHub hub) {
    RouteGroupBuilder routes = app.MapGroup("/api/events");
    routes.AddEndpointFilter<JsonRequestFilter>();
    routes.AddRouteExceptionFilter(RouteExceptionPolicy.MissingKey | RouteExceptionPolicy.StorageAndShutdown);
    routes.MapGet("", (Delegate)((HttpContext http) => StreamAsync(http, hub)));
    routes.MapPost("/{streamId:guid}", (HttpContext http, Guid streamId) => UpdateAsync(http, sessions, hub, streamId));
    routes.MapPost("/{streamId:guid}/transcript", (HttpContext http, Guid streamId) =>
        UpdateTranscriptAsync(http, hub, streamId));
    routes.MapGet("/{streamId:guid}/transcript/{requestId:guid}/support/{id:guid}",
        (HttpContext http, Guid streamId, Guid requestId, Guid id) =>
            ReadTranscriptSupportAsync(http, hub, streamId, requestId, id));
    return routes;
  }

  private static async Task<IResult> StreamAsync(HttpContext http, SessionEventHub hub) {
    if (!hub.TryCreate(out SessionEventPage page))
      return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);

    try {
      http.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
      http.Response.StatusCode = StatusCodes.Status200OK;
      http.Response.ContentType = "text/event-stream; charset=utf-8";
      http.Response.Headers.CacheControl = "no-cache, no-store, no-transform";
      http.Response.Headers.ContentEncoding = "identity";
      http.Response.Headers["X-Accel-Buffering"] = "no";
      http.Response.Headers["X-Content-Type-Options"] = "nosniff";
      JsonSerializerOptions json = http.RequestServices.GetRequiredService<IOptions<JsonOptions>>().Value.SerializerOptions;
      await WriteEventAsync(http, "connected", new { stream = page.Id, boot = page.Boot }, json);

      while (!http.RequestAborted.IsCancellationRequested) {
        SessionSseRead next = await page.ReadNextAsync(http.RequestAborted);
        if (next.Closed)
          break;
        if (next.Heartbeat) {
          await http.Response.WriteAsync(": heartbeat\n\n", http.RequestAborted);
          await http.Response.Body.FlushAsync(http.RequestAborted);
        } else if (next.Transcript is { } transcript) {
          await WriteTranscriptAsync(http, transcript);
        } else if (next.Event is { } message) {
          await WriteEventAsync(http, message.Name, message.Data, json);
        }
      }
    } catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested) {
      // A disconnected page releases its bounded registrations below.
    } catch (IOException) {
      // The peer or an intermediary closed the streaming response.
    } finally {
      page.Dispose();
    }

    return Results.Empty;
  }

  private static async Task<IResult> UpdateAsync(HttpContext http, SessionManager sessions,
      SessionEventHub hub, Guid streamId) {
    if (streamId == Guid.Empty)
      return Results.BadRequest();
    SessionSetUpdate? update = await http.Request.ReadFromJsonAsync<SessionSetUpdate>(http.RequestAborted);
    Guid[] metrics = update?.Metrics ?? [];
    if (!IsSessionSet(update?.Open) || !IsSessionSet(update.Watched) || !IsSessionSet(metrics)
        || update.Watched.Except(update.Open).Any() || metrics.Except(update.Open).Any()
        || metrics.Intersect(update.Watched).Any())
      return Results.BadRequest();
    if (!hub.TryGet(streamId, out SessionEventPage page))
      return Results.NotFound();

    TranscriptWatchRequest? transcript = null;
    if (update.Transcript.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)) {
      JsonSerializerOptions json = http.RequestServices.GetRequiredService<IOptions<JsonOptions>>().Value.SerializerOptions;
      transcript = update.Transcript.Deserialize<TranscriptWatchRequest>(json);
      if (transcript is null || !transcript.IsValid()
          || (!transcript.ClearsSimple && !update.Watched.Contains(transcript.Session)))
        return Results.BadRequest();
    }
    if (transcript is { IsSimple: true })
      return Results.StatusCode(await page.UpdateAsync(sessions, update.Open, update.Watched, http.RequestAborted, metrics, transcript));
    await page.UpdateAsync(sessions, update.Open, update.Watched, http.RequestAborted, metrics);
    return update.Transcript.ValueKind == JsonValueKind.Undefined ? Results.NoContent() : SetTranscript(page, transcript);
  }

  private static async Task<IResult> UpdateTranscriptAsync(HttpContext http, SessionEventHub hub, Guid streamId) {
    if (streamId == Guid.Empty)
      return Results.BadRequest();
    if (!hub.TryGet(streamId, out SessionEventPage page))
      return Results.NotFound();
    TranscriptWatchRequest? request = await http.Request.ReadFromJsonAsync<TranscriptWatchRequest>(http.RequestAborted);
    if (request is not null && !request.IsValid())
      return Results.BadRequest();
    return request is { IsSimple: true }
        ? Results.StatusCode(await page.SetSimpleTranscriptAsync(request, http.RequestAborted))
        : SetTranscript(page, request);
  }

  private static async Task<IResult> ReadTranscriptSupportAsync(HttpContext http, SessionEventHub hub,
      Guid streamId, Guid requestId, Guid id) {
    if (requestId == Guid.Empty || id == Guid.Empty || !hub.TryGet(streamId, out SessionEventPage page))
      return Results.NotFound();
    var result = page.OpenTranscriptSupport(requestId, id);
    using var lease = result.Lease;
    if (lease is null)
      return SupportFailure(result.Failure ?? TranscriptSupportFailure.Missing, result.Session);
    if (lease.IsCurrent() is { } failure)
      return SupportFailure(failure, lease.Session);

    http.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
    http.Response.ContentType = "application/octet-stream";
    http.Response.ContentLength = lease.Descriptor.ByteLength;
    http.Response.Headers.CacheControl = "no-store";
    http.Response.Headers["X-Content-Type-Options"] = "nosniff";
    try {
      if (!await lease.WriteAsync(http.Response.Body, http.RequestAborted))
        http.Abort(); // A retracted or replaced closure must not finish as a usable response.
    } catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested || lease.Revoked.IsCancellationRequested) {
      http.Abort();
    } catch (IOException) {
      http.Abort();
    }
    return Results.Empty;
  }

  private static IResult SupportFailure(TranscriptSupportFailure failure, Guid session) => failure switch {
    TranscriptSupportFailure.Missing => Results.NotFound(),
    TranscriptSupportFailure.HistoryChanged => Results.Conflict(new { reason = "historyChanged", session }),
    _ => Results.Conflict(new { reason = "supportUnavailable" }),
  };

  private static IResult SetTranscript(SessionEventPage page, TranscriptWatchRequest? request) =>
      page.SetTranscript(request) ? Results.NoContent() : Results.StatusCode(StatusCodes.Status503ServiceUnavailable);

  private static async Task WriteTranscriptAsync(HttpContext http, TranscriptPageFrame message) {
    var writer = http.Response.BodyWriter;
    BufferTranscript(writer, message);
    await writer.FlushAsync(http.RequestAborted);
  }

  private static void BufferTranscript(IBufferWriter<byte> writer, TranscriptPageFrame message) {
    writer.Write(Encoding.UTF8.GetBytes($"event: {message.Frame.Name}\ndata: "));
    writer.Write(message.Frame.Body.AsSpan(0, message.Frame.Body.Length - 1));
    if (message.Timing is { } timing) {
      writer.Write(",\"timing\":"u8);
      writer.Write(JsonSerializer.SerializeToUtf8Bytes(timing.AtWrite(), TranscriptFrame.Json));
    }
    writer.Write(Encoding.UTF8.GetBytes($",\"requestId\":\"{message.RequestId:D}\"}}\n\n"));
  }

  private static async Task WriteEventAsync(HttpContext http, string name, object data, JsonSerializerOptions json) {
    string payload = JsonSerializer.Serialize(data, json);
    await http.Response.WriteAsync($"event: {name}\ndata: {payload}\n\n", http.RequestAborted);
    await http.Response.Body.FlushAsync(http.RequestAborted);
  }

  private static bool IsSessionSet([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] Guid[]? ids) =>
      ids is not null && ids.Length <= SessionEventQueue.MaxOpenSessions
      && !ids.Contains(Guid.Empty) && ids.Distinct().Count() == ids.Length;

  private sealed record SessionSetUpdate(Guid[]? Open, Guid[]? Watched, Guid[]? Metrics = null,
      JsonElement Transcript = default);
}
