using Microsoft.Extensions.AI;
using Urd.Core.Security;
using Urd.Core.Usage;

namespace Urd.Core.Providers;

// A secret-free view of one configured route. Credentials and catalogue are supplied anew on each attempt.
internal readonly struct Provider(ProviderConnection connection, ProviderRequests requests) {
  internal ProviderConnection Connection { get; } = connection;
  private bool IsCopilot => Connection.Route == ProviderRoute.GitHubCopilot;

  internal LlmModel GetModel(LlmSelection selection) {
    if (selection.Connection != Connection)
      throw new ArgumentException("The model belongs to another provider.", nameof(selection));
    return new(this, selection);
  }

  internal IAsyncEnumerable<ChatResponseUpdate> StreamAsync(LlmApi? api, IEnumerable<ChatMessage> messages,
      ChatOptions options, CancellationToken cancellationToken) =>
      requests.GetStreamingResponseAsync(this, api, messages, options, cancellationToken);

  internal ProviderModelCatalog ReadModels(ProviderModelCatalog? catalog, ModelPriceCatalog? prices) {
    ProviderConnection routeConnection = Connection;
    catalog ??= new(routeConnection.Id, null, []);
    return catalog with {
      // Sample before enrichment so a concurrent publication can still trigger a reread.
      ReferenceCapturedAt = prices?.MetadataCapturedAt,
      Models = catalog.Models.Select(model => {
        UsageRates? rates = prices?.FindRates(routeConnection, model.Id, remoteModel: model.OllamaRemoteModel);
        ModelCatalogMetadata? metadata = prices?.FindMetadata(routeConnection, model.Id, model.OllamaRemoteModel);
        return model with {
          Price = model.Price ?? (rates is null ? null :
              new ProviderModelPrice(rates.Input, rates.Output, rates.Source, rates.CapturedAt, rates.CachedInput)),
          Family = ModelIdentity.Resolve(routeConnection, model),
          ReleaseDate = model.ReleaseDate ?? metadata?.ReleaseDate,
          ModelSeries = model.ModelSeries ?? metadata?.ModelSeries,
          CanonicalModelId = model.CanonicalModelId ?? metadata?.CanonicalModelId,
          ImagesProhibited = model.SupportsImages == false,
          SupportsImages = model.SupportsImages ?? metadata?.SupportsImages
        };
      }).ToArray()
    };
  }

  internal async Task<ProviderModelCatalog> RefreshModelsAsync(ProviderCredentials? credentials,
      OpenAIModelProbe probe, GitHubCopilotModels copilot, CancellationToken token) {
    IReadOnlyList<ProviderModel> models = IsCopilot
        ? await copilot.GetModelsAsync(credentials!, token)
        : await probe.GetModelsAsync(Connection, credentials, token);
    return new(Connection.Id, DateTimeOffset.UtcNow, models);
  }

  internal LlmSelection ResolveSelection(ProviderModel model, string? reasoningEffort, ModelSettings? overrides,
      ModelPriceCatalog? prices) {
    ModelFamily family = overrides is { FamilyExplicit: true }
        ? overrides.Family : ModelIdentity.Resolve(Connection, model);
    string effort = reasoningEffort ?? ModelReasoning.Default;
    effort = ModelReasoning.Resolve(Connection, model, effort) ?? effort;
    // User settings can override reference hints, not a route's explicit rejection.
    bool supportsImages = model.SupportsImages != false && (overrides?.SupportsImages ?? model.SupportsImages
        ?? prices?.FindMetadata(Connection, model.Id, model.OllamaRemoteModel)?.SupportsImages ?? true);
    return new(Connection, model.Id, effort, family, supportsImages, overrides?.ContextWindow ?? model.ContextWindow,
        IsCopilot ? model.Api : null);
  }

  internal Task<ProviderCredentials> RefreshCredentialsAsync(ProviderState state, ChatGptAuthentication chatGpt,
      GitHubCopilotAuthentication copilot, OpenCodeGoAuthentication go, CancellationToken token) => Connection.Route switch {
    ProviderRoute.GitHubCopilot => copilot.RefreshAsync(state.Registration!, state.Credentials!, token),
    ProviderRoute.OpenCodeGo => go.RefreshAsync(state.Registration!, state.Credentials!, token),
    ProviderRoute.ChatGpt => chatGpt.RefreshAsync(state.Registration!, state.Credentials!, token),
    _ => throw new ProviderOperationException(ProviderFailure.ConnectionChanged)
  };

  internal bool EndpointChanged(ProviderCredentials previous, ProviderCredentials current) => IsCopilot &&
      GitHubCopilotAuthentication.GetEndpoint(previous) != GitHubCopilotAuthentication.GetEndpoint(current);

  internal bool RequiresSignIn(Exception failure, bool signInRejected) => Connection.Route switch {
    ProviderRoute.OpenCodeGo => failure is not ProviderOperationException { Failure: ProviderFailure.ConnectionChanged },
    ProviderRoute.GitHubCopilot => failure is not ProfileSecretException &&
        (signInRejected || failure is ProviderOperationException { Failure: ProviderFailure.AuthenticationRequired }),
    _ => failure is not ProfileSecretException and not ProviderOperationException {
      Failure: ProviderFailure.ProviderUnavailable or ProviderFailure.ConnectionChanged
    }
  };

  internal (ProviderState State, ChatOptions Options) SelectInference(ProviderState state, ChatOptions options,
      LlmApi? expectedModelApi) {
    ProviderModel? model = state.Catalog?.Models.FirstOrDefault(candidate => candidate.Id == options.ModelId);
    if (IsCopilot) {
      if (model?.Api is not { } api || expectedModelApi is { } expected && expected != api)
        throw new ProviderOperationException(ProviderFailure.ConnectionChanged,
            "This Copilot model or its protocol changed. Refresh the catalog and reselect the model.");
      state = state with { Connection = state.Connection with {
        Api = api, Endpoint = GitHubCopilotAuthentication.GetEndpoint(state.Credentials!)
      } };
    }
    if (ModelReasoning.ReadExplicit(options) is { } effort) {
      string? resolved = ModelReasoning.Resolve(state.Connection, model, effort);
      if (resolved != effort) {
        options = options.Clone();
        ModelReasoning.Apply(options, resolved);
      }
    }
    return (state, options);
  }
}
