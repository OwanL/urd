using System.Text.Json.Serialization;
using Urd.Core.Preferences;
using Urd.Core.Sessions;
using Urd.Core.Storage;

namespace Urd.Server;

// Exposes simple application preferences through the local browser API.
internal static class PreferencesRoutes {
  internal static void MapPreferences(this IEndpointRouteBuilder app, PreferenceManager preferences, SessionManager sessions, UrdStore store) {
    RouteGroupBuilder routes = app.MapGroup("/api/preferences");
    routes.AddEndpointFilter<JsonRequestFilter>();
    routes.AddRouteExceptionFilter(RouteExceptionPolicy.StorageAndShutdown
        | RouteExceptionPolicy.ArgumentErrorBody | RouteExceptionPolicy.CancellationStatus);
    routes.MapGet("", (Delegate)(() => Results.Ok(preferences.Read())));
    routes.MapGet("/resources", (Delegate)(async (HttpContext http) =>
        Results.Ok(await sessions.ReadStartingResourcesAsync(http.RequestAborted))));
    routes.MapPost("/working-directory", (Delegate)((HttpContext http) => SetWorkingDirectoryAsync(http, preferences, store)));
    routes.MapPost("/ui", (Delegate)((HttpContext http) => SetUiAsync(http, preferences)));
    routes.MapPost("/compaction-trigger",
        (Delegate)((HttpContext http) => SetCompactionTriggerTokenCountAsync(http, preferences)));
    routes.MapPost("/model-choice", (Delegate)((HttpContext http) => SetModelChoiceAsync(http, preferences)));
    routes.MapPost("/model-bucket", (Delegate)((HttpContext http) => SetBucketModelsAsync(http, preferences)));
    routes.MapPost("/model-favorites", (Delegate)((HttpContext http) => SetModelFavoritesAsync(http, preferences)));
    routes.MapPost("/hidden-models", (Delegate)((HttpContext http) => SetHiddenModelsAsync(http, preferences)));
    routes.MapPost("/subagent-depth", (Delegate)((HttpContext http) => SetMaxSubagentDepthAsync(http, preferences)));
    routes.MapPost("/subagent-providers", (Delegate)((HttpContext http) => SetSubagentProvidersAsync(http, preferences)));
    routes.MapPost("/protected-resources", (Delegate)((HttpContext http) => SetProtectedItemsAsync(http, preferences)));
    routes.MapPost("/source-preview", (Delegate)((HttpContext http) => PreviewSourcesAsync(http, sessions)));
    routes.MapPost("/source-ignores", (Delegate)((HttpContext http) => SetSourceIgnoresAsync(http, preferences)));
    routes.MapGet("/sources", (Delegate)((HttpContext http) => ReadSourcesAsync(http, sessions)));
    routes.MapPost("/source-selection", (Delegate)((HttpContext http) => SetSourceSelectionAsync(http, preferences)));
    routes.MapPost("/source-filename", (Delegate)((HttpContext http) => SetSourceFilenameAsync(http, preferences)));
    routes.MapPost("/source-path-rule/remove", (Delegate)((HttpContext http) => RemoveSourcePathRuleAsync(http, preferences)));
  }

  private static async Task<IResult> SetWorkingDirectoryAsync(HttpContext http, PreferenceManager preferences, UrdStore store) {
    WorkingDirectoryRequest? body = await http.Request.ReadFromJsonAsync<WorkingDirectoryRequest>(http.RequestAborted);
    if (body is null)
      return Results.BadRequest();

    preferences.SetWorkingDirectory(body.WorkingDirectory);
    if (body.WorkingDirectory is not null)
      store.WarmInstructionResources();
    return Results.Ok(preferences.Read());
  }

  private static async Task<IResult> SetUiAsync(HttpContext http, PreferenceManager preferences) {
    UiPreferencesRequest? body = await http.Request.ReadFromJsonAsync<UiPreferencesRequest>(http.RequestAborted);
    if (body is null || (body.AlwaysAnimate is null && body.AttentionSounds is null))
      return Results.BadRequest();

    preferences.SetUi(body.AlwaysAnimate, body.AttentionSounds);
    return Results.Ok(preferences.Read());
  }

  private static async Task<IResult> SetCompactionTriggerTokenCountAsync(
      HttpContext http, PreferenceManager preferences) {
    CompactionTriggerRequest? body = await http.Request.ReadFromJsonAsync<CompactionTriggerRequest>(http.RequestAborted);
    if (body is null) return Results.BadRequest();

    preferences.SetCompactionTriggerTokenCount(body.CompactionTriggerTokenCount);
    return Results.Ok(preferences.Read());
  }

  private static async Task<IResult> SetModelChoiceAsync(HttpContext http, PreferenceManager preferences) {
    ModelChoiceRequest? body = await http.Request.ReadFromJsonAsync<ModelChoiceRequest>(http.RequestAborted);
    if (body is null)
      return Results.BadRequest();

    preferences.SetModelChoice(body.Purpose, body.Choice);
    return Results.Ok(preferences.Read());
  }

  private static async Task<IResult> SetBucketModelsAsync(HttpContext http, PreferenceManager preferences) {
    ModelBucketRequest? body = await http.Request.ReadFromJsonAsync<ModelBucketRequest>(http.RequestAborted);
    if (body is null)
      return Results.BadRequest();

    preferences.SetBucketModels(body.Bucket, body.Models);
    return Results.Ok(preferences.Read());
  }

  private static async Task<IResult> SetModelFavoritesAsync(HttpContext http, PreferenceManager preferences) {
    ModelFavoritesRequest? body = await http.Request.ReadFromJsonAsync<ModelFavoritesRequest>(http.RequestAborted);
    if (body?.Favorites is null)
      return Results.BadRequest();

    preferences.SetModelFavorites(body.Favorites);
    return Results.Ok(preferences.Read());
  }

  private static async Task<IResult> SetHiddenModelsAsync(HttpContext http, PreferenceManager preferences) {
    HiddenModelsRequest? body = await http.Request.ReadFromJsonAsync<HiddenModelsRequest>(http.RequestAborted);
    if (body?.Models is null)
      return Results.BadRequest();

    preferences.SetHiddenModels(body.Models, body.Hidden);
    return Results.Ok(preferences.Read());
  }

  private static async Task<IResult> SetMaxSubagentDepthAsync(HttpContext http, PreferenceManager preferences) {
    SubagentDepthRequest? body = await http.Request.ReadFromJsonAsync<SubagentDepthRequest>(http.RequestAborted);
    if (body is null)
      return Results.BadRequest();

    preferences.SetMaxSubagentDepth(body.MaxSubagentDepth);
    return Results.Ok(preferences.Read());
  }

  private static async Task<IResult> SetSubagentProvidersAsync(HttpContext http, PreferenceManager preferences) {
    SubagentProvidersRequest? body = await http.Request.ReadFromJsonAsync<SubagentProvidersRequest>(http.RequestAborted);
    if (body is null)
      return Results.BadRequest();

    preferences.SetSubagentProviders(body.ConnectionIds);
    return Results.Ok(preferences.Read());
  }

  private static async Task<IResult> SetProtectedItemsAsync(HttpContext http, PreferenceManager preferences) {
    ProtectedItemsRequest? body = await http.Request.ReadFromJsonAsync<ProtectedItemsRequest>(http.RequestAborted);
    if (body is null)
      return Results.BadRequest();

    preferences.SetProtectedItems(body.Category, body.Items);
    return Results.Ok(preferences.Read());
  }

  private static async Task<IResult> PreviewSourcesAsync(HttpContext http, SessionManager sessions) {
    SourcePreviewRequest? body = await http.Request.ReadFromJsonAsync<SourcePreviewRequest>(http.RequestAborted);
    if (body?.Rules?.Paths is null || body.Rules.Filenames is null)
      return Results.BadRequest();

    SourceIgnoreRules rules = new() {
      Instructions = body.Category == "instructions" ? body.Rules.Paths : [],
      Skills = body.Category == "skills" ? body.Rules.Paths : [],
      InstructionIncludes = body.Category == "instructions" ? body.Rules.Includes ?? [] : [],
      SkillIncludes = body.Category == "skills" ? body.Rules.Includes ?? [] : [],
      Filenames = body.Rules.Filenames
    };
    SourcePreview preview = await sessions.PreviewSourcesAsync(body.Category!, rules, http.RequestAborted);
    return Results.Ok(new {
      preview.Paths, preview.WorkingDirectory, preview.EligibleCount, preview.EstimatedTokens, preview.Partial,
      Filenames = body.Category == "instructions" ? SourceIgnoreRules.InstructionFilenames : []
    });
  }

  private static async Task<IResult> SetSourceIgnoresAsync(HttpContext http, PreferenceManager preferences) {
    SourceIgnoresRequest? body = await http.Request.ReadFromJsonAsync<SourceIgnoresRequest>(http.RequestAborted);
    if (body?.Paths is null || body.Filenames is null)
      return Results.BadRequest();
    preferences.SetSourceIgnores(body.Category!, body.Paths, body.Filenames, body.Includes);
    return Results.Ok(preferences.Read());
  }

  private static async Task<IResult> ReadSourcesAsync(HttpContext http, SessionManager sessions) {
    var (rules, instructions, skills) = await sessions.PreviewSourcesAsync(http.RequestAborted);
    return Results.Ok(new {
      instructions.WorkingDirectory,
      Rules = rules,
      Instructions = PreviewCategory(instructions),
      Skills = PreviewCategory(skills),
      Filenames = SourceIgnoreRules.InstructionFilenames
    });
  }

  private static object PreviewCategory(SourcePreview preview) =>
      new { preview.Paths, preview.EligibleCount, preview.EstimatedTokens, preview.Partial };

  private static async Task<IResult> SetSourceSelectionAsync(HttpContext http, PreferenceManager preferences) {
    SourceSelectionRequest? body = await http.Request.ReadFromJsonAsync<SourceSelectionRequest>(http.RequestAborted);
    return body is null ? Results.BadRequest() :
        Results.Ok(preferences.SetSourceSelection(body.Path, body.Kind, body.Included));
  }

  private static async Task<IResult> SetSourceFilenameAsync(HttpContext http, PreferenceManager preferences) {
    SourceFilenameRequest? body = await http.Request.ReadFromJsonAsync<SourceFilenameRequest>(http.RequestAborted);
    return body is null ? Results.BadRequest() : Results.Ok(preferences.SetSourceFilenameIgnored(body.Filename, body.Ignored));
  }

  private static async Task<IResult> RemoveSourcePathRuleAsync(HttpContext http, PreferenceManager preferences) {
    RemoveSourcePathRuleRequest? body = await http.Request.ReadFromJsonAsync<RemoveSourcePathRuleRequest>(http.RequestAborted);
    return body is null ? Results.BadRequest() : Results.Ok(preferences.RemoveSourcePathRule(body.Path, body.Kind, body.Rule));
  }

  private sealed record WorkingDirectoryRequest(string? WorkingDirectory);
  private sealed record UiPreferencesRequest(bool? AlwaysAnimate = null, bool? AttentionSounds = null);
  private sealed record CompactionTriggerRequest(
      [property: JsonRequired, JsonNumberHandling(JsonNumberHandling.Strict)] int? CompactionTriggerTokenCount);
  private sealed record ModelChoiceRequest(AuxiliaryModelPurpose Purpose, ModelChoice Choice);
  private sealed record ModelBucketRequest(ModelBucket Bucket,
      [property: JsonRequired] ConfiguredModel[] Models);
  private sealed record ModelFavoritesRequest([property: JsonRequired] ModelFavorite[] Favorites);
  private sealed record HiddenModelsRequest(
      [property: JsonRequired] ModelIdentity[]? Models, [property: JsonRequired] bool Hidden);
  private sealed record SubagentDepthRequest(
      [property: JsonRequired, JsonNumberHandling(JsonNumberHandling.Strict)] int MaxSubagentDepth);
  private sealed record SubagentProvidersRequest([property: JsonRequired] Guid[]? ConnectionIds);
  private sealed record ProtectedItemsRequest(ProtectedResourceCategory Category, string[] Items);
  private sealed record SourceRulesRequest(string[]? Paths, string[]? Filenames, string[]? Includes = null);
  private sealed record SourcePreviewRequest(string? Category, SourceRulesRequest? Rules);
  private sealed record SourceIgnoresRequest(string? Category, string[]? Paths, string[]? Filenames, string[]? Includes = null);
  private sealed record SourceSelectionRequest(string Path, string Kind, [property: JsonRequired] bool Included);
  private sealed record SourceFilenameRequest(string Filename, [property: JsonRequired] bool Ignored);
  private sealed record RemoveSourcePathRuleRequest(string Path, string Kind, string Rule);
}
