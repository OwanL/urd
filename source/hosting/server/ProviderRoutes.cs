using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.AspNetCore.Http.Features;
using Urd.Core.Providers;
using Urd.Core.Preferences;
using Urd.Core.Storage;
using static Urd.Server.HttpRouteHelpers;

namespace Urd.Server;

// Exposes provider management without starting work on offline reads or returning credentials.
internal static class ProviderRoutes {
  internal static void MapProviders(this IEndpointRouteBuilder app, ProviderManager providers, PreferenceManager preferences,
      UrdStore store) {
    RouteGroupBuilder routes = app.MapGroup("/api/providers");
    routes.AddEndpointFilter<JsonRequestFilter>();
    routes.AddRouteExceptionFilter(RouteExceptionPolicy.MissingKey | RouteExceptionPolicy.StorageAndShutdown
        | RouteExceptionPolicy.CancellationStatus,
        (_, failure) => failure is ProviderOperationException providerFailure ? MapProviderFailure(providerFailure) : null);
    routes.MapGet("", (Delegate)(async (HttpContext http) => Results.Ok(await providers.ListAsync(http.RequestAborted))));
    routes.MapGet("/available", (Delegate)(async (HttpContext http) =>
        Results.Ok(await providers.ListAvailableAsync(http.RequestAborted))));
    routes.MapGet("/health", (Delegate)((HttpContext http) => ProviderHealthRead.ReadAsync(providers, store.Sessions,
        http.RequestAborted)));
    routes.MapGetWithQuery("/model-reference", async (HttpContext http, IHostApplicationLifetime lifetime, DateTimeOffset? since) => {
      using var observation = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted, lifetime.ApplicationStopping);
      return Results.Ok(new { changed = await providers.ObserveModelReferenceAsync(since, observation.Token) });
    });
    routes.MapPost("/openai", (Delegate)((HttpContext http) => AddAsync(http, providers.AddOpenAIAsync)));
    routes.MapPost("/chatgpt", (Delegate)((HttpContext http) => AddAsync(http, providers.AddChatGptAsync)));
    routes.MapPost("/github-copilot", (Delegate)((HttpContext http) => AddAsync(http, providers.AddGitHubCopilotAsync)));
    routes.MapPost("/opencode-go", (Delegate)((HttpContext http) => AddAsync(http, providers.AddOpenCodeGoAsync)));
    routes.MapPost("/custom", async (HttpContext http) => {
      CustomProviderSettings settings = await ReadAsync<CustomProviderSettings>(http);
      ProviderConnection connection = await providers.AddCustomAsync(settings);
      return Results.Created($"/api/providers/{connection.Id:D}", connection);
    });
    routes.MapGet("/{connectionId:guid}", async (HttpContext http, Guid connectionId) =>
        Results.Ok(await providers.GetAsync(connectionId, http.RequestAborted)));
    routes.MapPost("/{connectionId:guid}/rename", async (HttpContext http, Guid connectionId) => {
      var body = await ReadAsync<RenameRequest>(http);
      if (body.ExpectedName is null)
        return Results.BadRequest();
      return Results.Ok(await providers.RenameAsync(connectionId, body.Name, body.ExpectedName));
    });
    routes.MapPost("/{connectionId:guid}/custom-settings", async (HttpContext http, Guid connectionId) => {
      var edit = await ReadAsync<CustomProviderEdit>(http);
      if (edit.Expected?.Id != connectionId)
        return Results.BadRequest();
      return Results.Ok(await providers.UpdateCustomAsync(edit.Expected, edit.Settings));
    });
    routes.MapPost("/{connectionId:guid}/remove", async (HttpContext http, Guid connectionId) => {
      await HttpJson.RequireEmptyAsync(http.Request, http.RequestAborted);
      await providers.RemoveAsync(connectionId);
      return Results.NoContent();
    });
    routes.MapPost("/{connectionId:guid}/api-key", async (HttpContext http, Guid connectionId) => {
      ApiKeyRequest body = await ReadAsync<ApiKeyRequest>(http);
      if (body.Connection is null || body.Connection.Id != connectionId)
        return Results.BadRequest();
      return Results.Ok(await providers.SetApiKeyAsync(body.Connection, body.ApiKey));
    });
    routes.MapGet("/{connectionId:guid}/credentials", async (HttpContext http, Guid connectionId) =>
        Results.Ok(await providers.GetCredentialStatusAsync(connectionId, http.RequestAborted)));
    routes.MapPost("/{connectionId:guid}/sign-in", async (HttpContext http, Guid connectionId) => {
      await HttpJson.RequireEmptyAsync(http.Request, http.RequestAborted);
      return Results.Ok(await providers.BeginSignInAsync(connectionId));
    });
    routes.MapGet("/sign-ins/{signInId:guid}", async (HttpContext http, Guid signInId) =>
        Results.Ok(await providers.GetSignInAsync(signInId, http.RequestAborted)));
    routes.MapPost("/sign-ins/{signInId:guid}/cancel", async (HttpContext http, Guid signInId) => {
      await HttpJson.RequireEmptyAsync(http.Request, http.RequestAborted);
      return Results.Ok(await providers.CancelSignInAsync(signInId));
    });
    routes.MapPost("/{connectionId:guid}/disconnect", async (HttpContext http, Guid connectionId) => {
      await HttpJson.RequireEmptyAsync(http.Request, http.RequestAborted);
      return Results.Ok(await providers.DisconnectAsync(connectionId));
    });
    routes.MapGet("/{connectionId:guid}/bucket-suggestions", async (HttpContext http, Guid connectionId) =>
        Results.Ok(await providers.GetBucketSuggestionsAsync(connectionId, preferences, http.RequestAborted)));
    routes.MapPost("/{connectionId:guid}/bucket-suggestions", async (HttpContext http, Guid connectionId) => {
      BucketSuggestions proposal = await ReadAsync<BucketSuggestions>(http);
      return await providers.ConfirmBucketSuggestionsAsync(connectionId, proposal, preferences, http.RequestAborted)
          ? Results.NoContent() : Results.Conflict();
    });
    routes.MapGet("/{connectionId:guid}/models", async (HttpContext http, Guid connectionId) =>
        Results.Ok(await providers.GetModelCatalogAsync(connectionId, http.RequestAborted)));
    routes.MapGet("/{connectionId:guid}/model-settings", async (HttpContext http, Guid connectionId) =>
        Results.Ok(await providers.GetModelSettingsAsync(connectionId, http.RequestAborted)));
    routes.MapPost("/{connectionId:guid}/model-settings", async (HttpContext http, Guid connectionId) => {
      ModelSettings settings = await ReadAsync<ModelSettings>(http);
      if (settings.ConnectionId != connectionId)
        return Results.BadRequest();
      return Results.Ok(await providers.SaveModelSettingsAsync(settings));
    });
    routes.MapPostWithQuery("/{connectionId:guid}/models/refresh", async (HttpContext http, Guid connectionId, bool? waitForActive) => {
      await HttpJson.RequireEmptyAsync(http.Request, http.RequestAborted);
      ProviderModelCatalog catalog = waitForActive == true
          ? await providers.RefreshOrObserveModelCatalogAsync(connectionId, http.RequestAborted)
          : await providers.RefreshModelCatalogAsync(connectionId);
      return Results.Ok(catalog);
    });
    routes.MapPost("/{connectionId:guid}/model-tests", async (HttpContext http, Guid connectionId) => {
      ModelTestRequest body = await ReadAsync<ModelTestRequest>(http);
      return Results.Ok(await providers.TestModelAsync(connectionId, body.ModelId, http.RequestAborted));
    });
    app.MapGet("/auth/callback", (Delegate)((HttpContext http) => CompleteSignInAsync(http, providers)));
  }

  private static async Task<IResult> AddAsync(HttpContext http, Func<string, Task<ProviderConnection>> add) {
    NameRequest body = await ReadAsync<NameRequest>(http);
    ProviderConnection connection = await add(body.Name);
    return Results.Created($"/api/providers/{connection.Id:D}", connection);
  }

  private static async Task<T> ReadAsync<T>(HttpContext http) where T : class =>
      await http.Request.ReadFromJsonAsync<T>(http.RequestAborted)
          ?? throw new ArgumentException("A JSON object is required.");

  private static IResult MapProviderFailure(ProviderOperationException failure) {
    int status = failure.Failure switch {
      ProviderFailure.ConnectionChanged or ProviderFailure.Disconnecting or
          ProviderFailure.AuthenticationRequired or ProviderFailure.PlanAccessDenied or
          ProviderFailure.CopilotNotConfigured or ProviderFailure.CatalogRefreshInProgress => StatusCodes.Status409Conflict,
      ProviderFailure.SignInRejected => StatusCodes.Status400BadRequest,
      ProviderFailure.DiscoveryUnsupported => StatusCodes.Status422UnprocessableEntity,
      ProviderFailure.CredentialsUnavailable => StatusCodes.Status503ServiceUnavailable,
      _ => StatusCodes.Status502BadGateway
    };
    return Results.Json(new { error = failure.Failure }, statusCode: status);
  }

  private static async Task<IResult> CompleteSignInAsync(HttpContext http, ProviderManager providers) {
    http.Response.Headers.CacheControl = "no-store";
    http.Response.Headers["Referrer-Policy"] = "no-referrer";
    if (CanHaveBody(http) || http.Request.Query.Any(pair => pair.Value.Count != 1)
        || !http.Request.Query.TryGetValue("state", out var state) || string.IsNullOrEmpty(state[0]))
      return Results.BadRequest();
    try {
      ProviderSignIn result = await providers.CompleteSignInAsync(state[0]!, http.Request.GetEncodedUrl());
      if (result.Status != ProviderSignInStatus.Completed)
        return Results.Text("Sign-in did not complete. Check its status through Urd.");
      return Results.Content("""
          <!doctype html><html lang="en"><meta charset="utf-8"><title>Urd sign-in</title>
          <link rel="icon" href="/favicon.ico" sizes="48x48">
          <link rel="icon" href="/favicon.svg" type="image/svg+xml" sizes="any">
          <p>Sign-in completed. You can close this page.</p><script>window.close()</script></html>
          """, "text/html; charset=utf-8");
    } catch (ProviderOperationException failure) when (failure.Failure == ProviderFailure.CredentialsUnavailable) {
      return MapProviderFailure(failure);
    } catch (ProviderOperationException) {
      return Results.BadRequest();
    } catch (InvalidOperationException) when (IsApplicationStopping(http)) {
      return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
    }
  }

  private static bool CanHaveBody(HttpContext http) =>
      http.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == true;

  internal sealed record CustomProviderEdit(ProviderConnection Expected, CustomProviderSettings Settings);
  private sealed record NameRequest(string Name);
  private sealed record RenameRequest(string Name, string ExpectedName);
  private sealed record ModelTestRequest(string ModelId);
  private sealed record ApiKeyRequest(ProviderConnection Connection, string ApiKey) {
    public override string ToString() => "[API key request]";
  }
}
