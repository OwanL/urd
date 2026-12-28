using System.Diagnostics.CodeAnalysis;
using System.Net.WebSockets;
using Microsoft.Extensions.AI;
using Urd.Core.Concurrency;
using Urd.Core.Preferences;
using Urd.Core.Security;
using Urd.Core.Storage;
using Urd.Core.Usage;

namespace Urd.Core.Providers;

// Owns saved-provider operations and joins its network work before borrowed storage can be disposed.
public sealed class ProviderManager : IDisposable {
  private static readonly TimeSpan CatalogRefreshStatusLifetime = TimeSpan.FromMinutes(10);
  private const int MaximumRetainedCatalogRefreshes = 64;
  private readonly ProviderStorage storage;
  private readonly ModelPriceCatalog? prices;
  private readonly ModelSettingsStorage modelSettings;
  private readonly AsyncLock gate = new();
  private readonly HttpMessageHandler handler;
  private readonly ResponsesSocketConnector? sockets;
  private readonly HttpClient client;
  private readonly ChatGptAuthentication authentication;
  private readonly GitHubCopilotAuthentication copilot;
  private readonly OpenCodeGoAuthentication go;
  private readonly string copilotClientId;
  private readonly OpenAIModelProbe modelProbe;
  private readonly GitHubCopilotModels copilotModels;
  private readonly ProviderSignIns signIns;
  private readonly ProviderRequests requests;
  private readonly TimeProvider clock;
  private readonly Dictionary<Guid, Task<ProviderState>> refreshes = [];
  private readonly Dictionary<Guid, CatalogRefreshWork> catalogRefreshes = [];
  private readonly Queue<CatalogRefreshHistoryEntry> catalogRefreshHistory = new();
  private readonly Dictionary<Guid, Task<ProviderDisconnectResult>> disconnects = [];
  private readonly Dictionary<Guid, long> signInRequired = [];
  private Task? shutdown;
  private bool stopping, disposed;

  // Only production installs a network connector. Injected transports never default to real network access.
  public ProviderManager(UrdStore store, Func<Uri> callbackUri, ModelPriceCatalog? prices = null,
      Action<ProviderDiagnostic>? diagnose = null, string? copilotClientId = null)
      : this(store, callbackUri, new SocketsHttpHandler { AllowAutoRedirect = false }, prices: prices,
          diagnose: diagnose, copilotClientId: ResolveCopilotClientId(copilotClientId), sockets: new()) { }

  // The manager owns this handler; test transports cannot fall back to real network access.
  internal ProviderManager(UrdStore store, Func<Uri> callbackUri, HttpMessageHandler handler, Uri? issuer = null,
      ModelPriceCatalog? prices = null, Func<string, Guid?, CancellationToken, Task<WebSocket>>? connectSocket = null,
      Action<ProviderDiagnostic>? diagnose = null, TimeProvider? retryClock = null,
      string? copilotClientId = null, TimeProvider? deviceClock = null, TimeProvider? readClock = null,
      ResponsesSocketConnector? sockets = null) {
    ArgumentNullException.ThrowIfNull(store);
    ArgumentNullException.ThrowIfNull(callbackUri);
    ArgumentNullException.ThrowIfNull(handler);
    storage = store.Providers;
    this.prices = prices;
    modelSettings = store.ModelSettings;
    this.handler = handler;
    this.sockets = sockets;
    if (sockets is not null) connectSocket = sockets.ConnectAsync;
    client = new(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
    authentication = new(handler, issuer);
    this.copilotClientId = string.IsNullOrWhiteSpace(copilotClientId)
        ? GitHubCopilotAuthentication.DefaultClientId : copilotClientId.Trim();
    copilot = new(client, this.copilotClientId, deviceClock);
    go = new(client, deviceClock);
    modelProbe = new(client);
    clock = retryClock ?? TimeProvider.System;
    copilotModels = new(client);
    var inference = new OpenAIInferenceClient(client, connectSocket: connectSocket, diagnose: diagnose, readClock: readClock);
    requests = new(gate, storage, modelSettings, inference, new(client),
        GetCredentialsAsync, ThrowIfStopping, EnsureAvailable, RequireCurrentGrant, store.Usage, prices, clock, diagnose,
        () => HealthAttention?.Invoke());
    signIns = new(storage, authentication, gate, callbackUri, InvalidateConnectionRequests, copilot, go, RefreshAfterSignInAsync);
  }

  // The client borrows this manager. Construction performs no network or credential access.
  public IChatClient CreateChatClient(ProviderConnection expectedBinding, LlmApi? modelApi = null) {
    ArgumentNullException.ThrowIfNull(expectedBinding);
    if (expectedBinding.Id == Guid.Empty)
      throw new ArgumentException("A saved provider connection is required.", nameof(expectedBinding));
    if (expectedBinding.Route == ProviderRoute.GitHubCopilot ? modelApi is null || !Enum.IsDefined(modelApi.Value) : modelApi is not null)
      throw new ArgumentException("A model API is required for Copilot and not used by other providers.", nameof(modelApi));
    ObjectDisposedException.ThrowIf(disposed, this);
    return new ProviderChatClient(new(expectedBinding, requests), modelApi);
  }

  internal LlmModel GetModel(LlmSelection selection) {
    selection.Validate();
    ObjectDisposedException.ThrowIf(disposed, this);
    return new Provider(selection.Connection, requests).GetModel(selection);
  }

  internal event Action? HealthAttention;
  internal event Action? CatalogRefreshed;
  internal event Action? SignedIn {
    add => signIns.CredentialsSaved += value;
    remove => signIns.CredentialsSaved -= value;
  }

  // Reads in-memory inference state only; an unused connection has an empty healthy snapshot.
  public ProviderHealthSnapshot ReadHealth(Guid connectionId) => requests.ReadHealth(connectionId);

  internal bool IsInferenceDown(Guid connectionId) => requests.IsInferenceDown(connectionId);

  public async Task<IReadOnlyList<ProviderConnection>> ListAsync(CancellationToken cancellationToken = default) {
    using var held = await gate.AcquireAsync(cancellationToken);
    ObjectDisposedException.ThrowIf(disposed, this);
    return storage.List();
  }

  public async Task<IReadOnlyList<ProviderConnection>> ListAvailableAsync(
      CancellationToken cancellationToken = default) {
    using var held = await gate.AcquireAsync(cancellationToken);
    ObjectDisposedException.ThrowIf(disposed, this);
    return AvailableProviders(null).Select(state => state.Connection).ToArray();
  }

  public async Task<ProviderConnection> GetAsync(Guid connectionId, CancellationToken cancellationToken = default) {
    using var held = await gate.AcquireAsync(cancellationToken);
    ObjectDisposedException.ThrowIf(disposed, this);
    return storage.GetMetadata(connectionId).Connection;
  }

  public Task<ProviderConnection> AddOpenAIAsync(string name) => AddAsync(new(Guid.NewGuid(), ValidateName(name),
      ProviderRoute.OpenAI, LlmApi.OpenAIResponses, ProviderConnection.OpenAIEndpoint, AuthenticationMethod.ApiKey));

  public Task<ProviderConnection> AddChatGptAsync(string name) => AddAsync(new(Guid.NewGuid(), ValidateName(name),
      ProviderRoute.ChatGpt, LlmApi.OpenAIResponses, ProviderConnection.OpenAIEndpoint, AuthenticationMethod.OAuth));

  public Task<ProviderConnection> AddGitHubCopilotAsync(string name) => AddAsync(new(Guid.NewGuid(), ValidateName(name),
      ProviderRoute.GitHubCopilot, LlmApi.OpenAIResponses, GitHubCopilotAuthentication.DefaultEndpoint, AuthenticationMethod.OAuth));

  public Task<ProviderConnection> AddOpenCodeGoAsync(string name) => AddAsync(new(Guid.NewGuid(), ValidateName(name),
      ProviderRoute.OpenCodeGo, LlmApi.OpenAIChatCompletions, OpenCodeGoRequest.InferenceEndpoint, AuthenticationMethod.OAuth));

  public Task<ProviderConnection> AddCustomAsync(CustomProviderSettings settings) {
    settings = ValidateCustom(settings);
    return AddAsync(new(Guid.NewGuid(), settings.Name, ProviderRoute.Custom,
        settings.Api, settings.Endpoint, settings.Authentication));
  }

  public async Task<ProviderConnection> RenameAsync(Guid connectionId, string name, string expectedName) {
    name = ValidateName(name);
    using var held = await gate.AcquireAsync();
    ThrowIfStopping();
    if (storage.GetMetadata(connectionId).Connection.Name != expectedName)
      throw new ProviderOperationException(ProviderFailure.ConnectionChanged);
    return storage.Rename(connectionId, name).Connection;
  }

  public async Task<ProviderConnection> UpdateCustomAsync(ProviderConnection expected, CustomProviderSettings settings) {
    ArgumentNullException.ThrowIfNull(expected);
    Guid connectionId = expected.Id;
    settings = ValidateCustom(settings);
    ProviderState updated;
    Task cancelled;
    using (await gate.AcquireAsync()) {
      ThrowIfStopping();
      ProviderState previous = storage.GetMetadata(connectionId);
      if (previous.Connection != expected)
        throw new ProviderOperationException(ProviderFailure.ConnectionChanged);
      if (previous.Disconnecting)
        throw new ProviderOperationException(ProviderFailure.Disconnecting);
      updated = storage.UpdateCustom(connectionId, settings);
      cancelled = updated.Generation != previous.Generation ? CancelRequestsAndDrainCatalogAsync(connectionId) : Task.CompletedTask;
      if (updated.Generation != previous.Generation)
        signInRequired.Remove(connectionId);
    }
    await cancelled;
    return updated.Connection;
  }

  public async Task RemoveAsync(Guid connectionId) {
    Task cancelled;
    using (await gate.AcquireAsync()) {
      ThrowIfStopping();
      if (disconnects.ContainsKey(connectionId))
        throw new ProviderOperationException(ProviderFailure.Disconnecting);
      storage.Remove(connectionId);
      signInRequired.Remove(connectionId);
      cancelled = JoinConnectionWorkAsync(connectionId);
    }
    await cancelled;
    using var held = await gate.AcquireAsync();
    signIns.Forget(connectionId);
    signInRequired.Remove(connectionId);
  }

  public async Task<ProviderCredentialStatus> SetApiKeyAsync(ProviderConnection connection, string apiKey) {
    ArgumentNullException.ThrowIfNull(connection);
    if (string.IsNullOrWhiteSpace(apiKey) || apiKey.Length > 16 * 1024 || apiKey.Contains('\r') || apiKey.Contains('\n'))
      throw new ArgumentException("An API key must be nonempty and fit within 16 KiB.", nameof(apiKey));
    Task cancelled;
    ProviderCredentialStatus status;
    using (await gate.AcquireAsync()) {
      ThrowIfStopping();
      ProviderState state = storage.Get(connection.Id);
      if (!SameBinding(state.Connection, connection))
        throw new ProviderOperationException(ProviderFailure.ConnectionChanged);
      if (state.Connection.Authentication != AuthenticationMethod.ApiKey)
        throw new ArgumentException("This connection does not use an API key.", nameof(connection));
      state.RequireCredentialsAvailable();
      ProviderState updated = storage.SetCredentials(connection.Id, state.Generation, null,
          new(apiKey, null, null, null, null, []));
      signInRequired.Remove(connection.Id);
      status = CredentialStatus(updated);
      cancelled = CancelRequestsAndDrainCatalogAsync(connection.Id);
    }
    await cancelled;
    return status;
  }

  public async Task<ProviderCredentialStatus> GetCredentialStatusAsync(
      Guid connectionId, CancellationToken cancellationToken = default) {
    using var held = await gate.AcquireAsync(cancellationToken);
    ObjectDisposedException.ThrowIf(disposed, this);
    return CredentialStatus(storage.Get(connectionId));
  }

  public Task<ProviderSignIn> BeginSignInAsync(Guid connectionId) => signIns.BeginAsync(connectionId);
  public Task<ProviderSignIn> GetSignInAsync(Guid signInId, CancellationToken cancellationToken = default) =>
      signIns.GetAsync(signInId, cancellationToken);
  public Task<ProviderSignIn> CancelSignInAsync(Guid signInId) => signIns.CancelAsync(signInId);
  public Task<ProviderSignIn> CompleteSignInAsync(string oauthState, string callbackUrl) =>
      signIns.CompleteAsync(oauthState, callbackUrl);

  public async Task<ProviderDisconnectResult> DisconnectAsync(Guid connectionId) {
    Task<ProviderDisconnectResult> result;
    TaskCompletionSource<ProviderDisconnectResult>? completion = null;
    Task joined = Task.CompletedTask;
    using (await gate.AcquireAsync()) {
      ThrowIfStopping();
      if (!disconnects.TryGetValue(connectionId, out result!)) {
        storage.BeginDisconnect(connectionId);
        completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        result = completion.Task;
        disconnects.Add(connectionId, result);
        joined = JoinConnectionWorkAsync(connectionId);
      }
    }
    if (completion is not null)
      _ = DisconnectAsync(connectionId, joined, completion);
    return await result;
  }

  public Task<bool> ObserveModelReferenceAsync(DateTimeOffset? since, CancellationToken cancellationToken) =>
      prices?.ObserveMetadataAsync(since, cancellationToken) ?? Task.FromResult(false);

  public async Task<ProviderModelCatalog> GetModelCatalogAsync(
      Guid connectionId, CancellationToken cancellationToken = default) {
    using var held = await gate.AcquireAsync(cancellationToken);
    ObjectDisposedException.ThrowIf(disposed, this);
    ProviderState state = storage.GetMetadata(connectionId);
    return new Provider(state.Connection, requests).ReadModels(state.Catalog, prices);
  }

  public async Task<BucketSuggestions> GetBucketSuggestionsAsync(Guid connectionId, PreferenceManager preferences,
      CancellationToken cancellationToken = default) {
    using var held = await gate.AcquireAsync(cancellationToken);
    ObjectDisposedException.ThrowIf(disposed, this);
    ProviderState state = storage.Get(connectionId);
    ProviderModelCatalog catalog = SuggestionCatalog(state);
    return new(state.Connection, preferences.SuggestBuckets(catalog));
  }

  public async Task<bool> ConfirmBucketSuggestionsAsync(Guid connectionId, BucketSuggestions proposal,
      PreferenceManager preferences, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(proposal);
    if (proposal.Connection is null || proposal.Connection.Id != connectionId || proposal.Assignments is null
        || proposal.Assignments.Any(item => item is null || !Enum.IsDefined(item.Bucket)
            || !ModelChoice.IsValidModelId(item.ModelId))
        || proposal.Assignments.Select(item => item.Bucket).Distinct().Count() != proposal.Assignments.Count)
      throw new ArgumentException("Invalid bucket suggestions.", nameof(proposal));
    using var held = await gate.AcquireAsync(cancellationToken);
    ThrowIfStopping();
    ProviderState state;
    try {
      state = storage.Get(connectionId);
    } catch (KeyNotFoundException) {
      return false;
    }
    if (state.Connection != proposal.Connection)
      return false;
    return preferences.ConfirmBuckets(state.Connection, SuggestionCatalog(state), proposal.Assignments);
  }

  private ProviderModelCatalog SuggestionCatalog(ProviderState state) =>
      CanUseWithoutSignIn(state, DateTimeOffset.UtcNow) && state.Catalog is not null
          ? state.Catalog : new(state.Connection.Id, null, []);

  internal async Task<bool> HasSelectedProvidersAsync(IReadOnlyList<Guid>? connectionIds,
      CancellationToken cancellationToken) {
    if (connectionIds is { Count: 0 })
      return false;

    using var held = await gate.AcquireAsync(cancellationToken);
    ObjectDisposedException.ThrowIf(disposed, this);
    return AvailableProviders(connectionIds).Any();
  }

  internal async Task<LlmSelection[]> ListAssignedSelectionsAsync(
      IReadOnlyList<ConfiguredModel> assignments, IReadOnlyList<Guid>? connectionIds, CancellationToken cancellationToken) {
    using var held = await gate.AcquireAsync(cancellationToken);
    ObjectDisposedException.ThrowIf(disposed, this);
    var assigned = assignments.ToLookup(model => model.ConnectionId);
    IReadOnlyList<Guid> requested = assigned.Select(group => group.Key)
        .Where(id => connectionIds?.Contains(id) != false).ToArray();
    var selections = new List<LlmSelection>();
    foreach (ProviderState state in AvailableProviders(requested)) {
      if (state.Catalog is not { Models.Count: > 0 } catalog)
        continue;
      var provider = new Provider(state.Connection, requests);
      IReadOnlyList<ModelSettings>? settings = null;
      foreach (ConfiguredModel assignment in assigned[state.Connection.Id]) {
        ProviderModel? model = catalog.Models.FirstOrDefault(candidate => candidate.Id == assignment.ModelId &&
            candidate.CanSelect(state.Connection));
        if (model is null)
          continue;
        settings ??= modelSettings.List(state.Connection.Id);
        ModelSettings? overrides = settings.FirstOrDefault(candidate => candidate.ModelId == model.Id);
        selections.Add(provider.ResolveSelection(model, assignment.ReasoningEffort, overrides, prices));
      }
    }
    return selections.ToArray();
  }

  public async Task<IReadOnlyList<ModelSettings>> GetModelSettingsAsync(
      Guid connectionId, CancellationToken cancellationToken = default) {
    using var held = await gate.AcquireAsync(cancellationToken);
    ObjectDisposedException.ThrowIf(disposed, this);
    return modelSettings.List(connectionId);
  }

  public async Task<ModelSettings> SaveModelSettingsAsync(ModelSettings settings) {
    using var held = await gate.AcquireAsync();
    ThrowIfStopping();
    return modelSettings.Save(settings);
  }

  public Task<ProviderModelCatalog> RefreshModelCatalogAsync(Guid connectionId) =>
      RefreshModelCatalogAsync(connectionId, CatalogRefreshMode.RejectActive, CancellationToken.None);

  internal Task<ProviderModelCatalog> RefreshOrObserveModelCatalogAsync(Guid connectionId, CancellationToken cancellationToken) =>
      RefreshModelCatalogAsync(connectionId, CatalogRefreshMode.ObserveActive, cancellationToken);

  private Task<ProviderModelCatalog> RefreshAfterSignInAsync(Guid connectionId, CancellationToken cancellationToken) =>
      RefreshModelCatalogAsync(connectionId, CatalogRefreshMode.AfterSignIn, cancellationToken);

  public async Task<ProviderModelRefreshOperation> StartModelCatalogRefreshAsync(Guid connectionId,
      CancellationToken cancellationToken = default) {
    using var held = await gate.AcquireAsync(cancellationToken);
    ThrowIfStopping();
    long generation = storage.GetMetadata(connectionId).Generation;
    if (!catalogRefreshes.TryGetValue(connectionId, out var active))
      active = BeginCatalogRefresh(connectionId, generation, CancellationToken.None);
    else if (active.Invalidated || active.Generation != generation)
      throw new ProviderOperationException(ProviderFailure.ConnectionChanged);

    active.OperationId ??= Guid.NewGuid();
    return new(active.OperationId.Value, connectionId, ProviderModelRefreshStatus.Running);
  }

  public async Task<ProviderModelRefreshOperation> GetModelCatalogRefreshStatusAsync(
      Guid operationId, CancellationToken cancellationToken = default) {
    using var held = await gate.AcquireAsync(cancellationToken);
    ObjectDisposedException.ThrowIf(disposed, this);

    foreach ((Guid connectionId, CatalogRefreshWork active) in catalogRefreshes) {
      if (active.OperationId != operationId)
        continue;
      return active.Invalidated
          ? new(operationId, connectionId, ProviderModelRefreshStatus.Failed, nameof(ProviderFailure.ConnectionChanged))
          : new(operationId, connectionId, ProviderModelRefreshStatus.Running);
    }

    var entry = catalogRefreshHistory.FirstOrDefault(item => item.Result.OperationId == operationId);
    if (entry is null || clock.GetElapsedTime(entry.FinishedAt) >= CatalogRefreshStatusLifetime)
      throw new KeyNotFoundException("The model catalog refresh operation was not found.");
    return entry.Result;
  }

  private async Task<ProviderModelCatalog> RefreshModelCatalogAsync(
      Guid connectionId, CatalogRefreshMode mode, CancellationToken cancellationToken) {
    while (true) {
      Task<ProviderModelCatalog> result;
      bool obsolete = false;
      using (await gate.AcquireAsync(cancellationToken)) {
        ThrowIfStopping();
        long generation = storage.GetMetadata(connectionId).Generation;
        if (catalogRefreshes.TryGetValue(connectionId, out var active)) {
          if (mode == CatalogRefreshMode.RejectActive)
            throw new ProviderOperationException(ProviderFailure.CatalogRefreshInProgress);
          result = active.Task;
          obsolete = active.Invalidated || active.Generation != generation;
          if (obsolete && mode == CatalogRefreshMode.ObserveActive)
            throw new ProviderOperationException(ProviderFailure.ConnectionChanged);
        } else {
          // HTTP callers can stop waiting without cancelling manager-owned discovery.
          var ownerCancellation = mode == CatalogRefreshMode.AfterSignIn ? cancellationToken : CancellationToken.None;
          result = BeginCatalogRefresh(connectionId, generation, ownerCancellation).Task;
        }
      }
      if (!obsolete)
        return await result.WaitAsync(cancellationToken);
      // Sign-in invalidated this older grant. Drain its refresh before admitting the new one.
      try {
        await result.WaitAsync(cancellationToken);
      } catch (Exception) when (!cancellationToken.IsCancellationRequested) {
        // Its outcome belongs to the invalidated grant.
      }
    }
  }

  // Register under the manager guard before dispatch so cancellation and shutdown can always join the work.
  private CatalogRefreshWork BeginCatalogRefresh(Guid connectionId, long generation, CancellationToken ownerCancellation) {
    var work = new CatalogRefreshWork(generation);
    catalogRefreshes.Add(connectionId, work);
    // Always dispatch, even if the owner has already cancelled: the worker must finish the registered task.
    _ = Task.Run(() => RunCatalogRefreshAsync(connectionId, work, ownerCancellation), CancellationToken.None);
    return work;
  }

  private async Task RunCatalogRefreshAsync(Guid connectionId, CatalogRefreshWork work, CancellationToken cancellationToken) {
    ProviderModelCatalog? catalog = null;
    Exception? failure = null;
    bool catalogSaved = false;
    try {
      catalog = await requests.RunRequestAsync(connectionId, async (state, token) => {
        var provider = new Provider(state.Connection, requests);
        ProviderModelCatalog fetchedCatalog = await provider.RefreshModelsAsync(state.Credentials, modelProbe, copilotModels, token);
        using var held = await gate.AcquireAsync(token);
        token.ThrowIfCancellationRequested();
        RequireCurrentGrant(state);
        if (!storage.SaveCatalog(connectionId, state.Generation, fetchedCatalog))
          throw new ProviderOperationException(ProviderFailure.ConnectionChanged);
        catalogSaved = true;
        return provider.ReadModels(fetchedCatalog, prices);
      }, cancellationToken, work.Generation);
    } catch (Exception error) {
      failure = error;
    }

    if (catalogSaved)
      NotifyCatalogRefreshed();
    using var guard = await gate.AcquireAsync(CancellationToken.None);
    catalogRefreshes.Remove(connectionId);
    if (work.Invalidated)
      failure ??= new ProviderOperationException(ProviderFailure.ConnectionChanged);
    if (work.OperationId is { } operationId) {
      string? reason = work.Invalidated ? nameof(ProviderFailure.ConnectionChanged) : CatalogRefreshFailureReason(failure);
      var status = reason is null ? ProviderModelRefreshStatus.Completed : ProviderModelRefreshStatus.Failed;
      RetainCatalogRefreshResult(new(operationId, connectionId, status, reason));
    }
    if (failure is null) {
      work.Completion.SetResult(catalog!);
    } else {
      work.Completion.SetException(failure);
      _ = work.Task.Exception;
    }
  }

  private static string? CatalogRefreshFailureReason(Exception? failure) => failure switch {
    null => null,
    ProviderOperationException provider => provider.Failure.ToString(),
    ProfileSecretException => nameof(ProviderFailure.CredentialsUnavailable),
    KeyNotFoundException => nameof(ProviderFailure.ConnectionChanged),
    OperationCanceledException => "Cancelled",
    _ => nameof(ProviderFailure.ProviderUnavailable)
  };

  private void RetainCatalogRefreshResult(ProviderModelRefreshOperation result) {
    long now = clock.GetTimestamp();
    while (catalogRefreshHistory.TryPeek(out var oldest) && (catalogRefreshHistory.Count >= MaximumRetainedCatalogRefreshes ||
        clock.GetElapsedTime(oldest.FinishedAt, now) >= CatalogRefreshStatusLifetime))
      catalogRefreshHistory.Dequeue();
    catalogRefreshHistory.Enqueue(new(result, now));
  }

  private void NotifyCatalogRefreshed() {
    try {
      CatalogRefreshed?.Invoke();
    } catch (Exception) {
      // A UI observer cannot turn a persisted catalog into a failed refresh.
    }
  }

  internal async Task<OpenCodeGoUsage> GetOpenCodeGoUsageAsync(Guid connectionId, CancellationToken cancellationToken) {
    ProviderState state;
    using (await gate.AcquireAsync(cancellationToken)) {
      ThrowIfStopping();
      state = storage.GetMetadata(connectionId);
      if (!state.Connection.IsOpenCodeGo)
        throw new ArgumentException("Expected an OpenCode Go connection.", nameof(connectionId));
    }
    return await requests.RunRequestAsync(connectionId, (current, token) => OpenCodeGoUsage.ReadAsync(client, current, token),
        cancellationToken, state.Generation);
  }

  public Task<ProviderModelTestResult> TestModelAsync(Guid connectionId, string modelId,
      CancellationToken cancellationToken = default) {
    if (string.IsNullOrWhiteSpace(modelId) || modelId.Length > 256 || modelId.Any(char.IsControl))
      throw new ArgumentException("A model ID must be nonempty and at most 256 characters.", nameof(modelId));
    return requests.RunRequestAsync(connectionId,
        (state, token) => ServiceUnavailableRetry.RunOnceAsync(
            () => requests.TestModelAsync(state, modelId, token),
            clock, token), cancellationToken);
  }

  public async Task ShutdownAsync() {
    Task joined;
    using (await gate.AcquireAsync()) {
      if (shutdown is null) {
        stopping = true;
        shutdown = Task.WhenAll(signIns.Shutdown(),
            requests.Cancel(),
            Task.WhenAll(refreshes.Values.Select(task => ObserveCompletion(task))),
            Task.WhenAll(catalogRefreshes.Values.Select(refresh => ObserveCompletion(refresh.Task))),
            Task.WhenAll(disconnects.Values.Select(task => ObserveCompletion(task))));
      }
      joined = shutdown;
    }
    await joined;
  }

  [SuppressMessage("Major Code Smell", "S3877", Justification =
      "Disposing an active manager would release transport before its owned asynchronous work has drained.")]
  public void Dispose() {
    if (disposed)
      return;
    if (shutdown is not { IsCompleted: true })
      throw new InvalidOperationException("Provider operations must finish shutdown before disposal.");
    client.Dispose();
    handler.Dispose();
    sockets?.Dispose();
    disposed = true;
  }

  private async Task<ProviderConnection> AddAsync(ProviderConnection connection) {
    using var held = await gate.AcquireAsync();
    ThrowIfStopping();
    return storage.Add(connection).Connection;
  }

  private async Task<ProviderState> GetCredentialsAsync(Guid connectionId, long generation, CancellationToken token) {
    Task<ProviderState> refreshed;
    TaskCompletionSource<ProviderState>? completion = null;
    ProviderState state;
    using (await gate.AcquireAsync(token)) {
      ThrowIfStopping();
      state = storage.Get(connectionId);
      EnsureAvailable(state);
      if (state.Generation != generation)
        throw new ProviderOperationException(ProviderFailure.ConnectionChanged);
      if (state.Connection.Authentication == AuthenticationMethod.None)
        return state;
      ProviderCredentials credentials = state.Credentials
          ?? throw new ProviderOperationException(ProviderFailure.AuthenticationRequired);
      if (credentials.RequiresSignIn)
        throw new ProviderOperationException(ProviderFailure.AuthenticationRequired);
      if (state.Connection.Authentication == AuthenticationMethod.ApiKey)
        return state;
      if (!HasPlanAccess(state))
        throw new ProviderOperationException(ProviderFailure.PlanAccessDenied);
      bool refreshRequired = !(credentials.ExpiresAt > DateTimeOffset.UtcNow.AddMinutes(1));
      if (!refreshRequired)
        return state;
      if (state.Registration is null || string.IsNullOrEmpty(credentials.RefreshToken))
        throw new ProviderOperationException(ProviderFailure.AuthenticationRequired);
      if (!refreshes.TryGetValue(connectionId, out refreshed!)) {
        completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        refreshed = completion.Task;
        refreshes.Add(connectionId, refreshed);
      }
    }
    if (completion is not null)
      _ = RefreshAsync(state, completion);
    state = await refreshed.WaitAsync(token);
    using (await gate.AcquireAsync(token))
      return RevalidateRefreshedCredentials(state, generation);
  }

  private ProviderState RevalidateRefreshedCredentials(ProviderState state, long generation) {
    EnsureAvailable(state);
    if (state.Credentials?.RequiresSignIn != false)
      throw new ProviderOperationException(ProviderFailure.AuthenticationRequired);
    if (!HasPlanAccess(state))
      throw new ProviderOperationException(ProviderFailure.PlanAccessDenied);
    ProviderState current = storage.Get(state.Connection.Id);
    EnsureAvailable(current);
    if (current.Generation != generation)
      throw new ProviderOperationException(ProviderFailure.ConnectionChanged);
    return current;
  }

  private async Task RefreshAsync(ProviderState state, TaskCompletionSource<ProviderState> completion) {
    Guid id = state.Connection.Id;
    var provider = new Provider(state.Connection, requests);
    bool signInRejected = false;
    ProviderCredentials? unsavedGoRotation = null;
    try {
      using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
      ProviderCredentials credentials = await provider.RefreshCredentialsAsync(state, authentication, copilot, go, timeout.Token);
      signInRejected = credentials.RequiresSignIn;
      if (state.Connection.Route == ProviderRoute.OpenCodeGo && !signInRejected)
        unsavedGoRotation = credentials;
      bool endpointChanged = provider.EndpointChanged(state.Credentials!, credentials);
      using var held = await gate.AcquireAsync();
      if (!storage.SaveRefresh(id, state.Generation, state.CredentialVersion, credentials, endpointChanged))
        throw new ProviderOperationException(ProviderFailure.ConnectionChanged);
      unsavedGoRotation = null;
      if (endpointChanged || !state.Credentials!.Scopes.ToHashSet(StringComparer.Ordinal).SetEquals(credentials.Scopes))
        requests.InvalidateHealth(id);
      completion.TrySetResult(storage.Get(id));
    } catch (Exception failure) {
      // A concurrent sign-in can supersede this grant after Console rotated the token.
      if (unsavedGoRotation is not null)
        await go.RevokeAsync(unsavedGoRotation, CancellationToken.None);
      // A lost refresh acknowledgement may have rotated the remote token; require explicit recovery.
      using var held = await gate.AcquireAsync();
      if (provider.RequiresSignIn(failure, signInRejected)) {
        signInRequired[id] = state.Generation;
        try {
          storage.SaveRefresh(id, state.Generation, state.CredentialVersion, state.Credentials! with { RequiresSignIn = true });
        } catch (Exception) {
          // If storage also failed, retain the local sign-in requirement and report the original failure.
        }
      }
      completion.TrySetException(failure);
      _ = completion.Task.Exception;
    } finally {
      using var held = await gate.AcquireAsync();
      refreshes.Remove(id);
    }
  }

  private async Task DisconnectAsync(Guid id, Task joined, TaskCompletionSource<ProviderDisconnectResult> completion) {
    try {
      await joined;
      ProviderState state;
      using (await gate.AcquireAsync())
        state = storage.Get(id);
      bool? revoked = null;
      if (state.Connection.Route is ProviderRoute.ChatGpt or ProviderRoute.OpenCodeGo && state.Registration is not null &&
          !string.IsNullOrEmpty(state.Credentials?.RefreshToken)) {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try {
          revoked = state.Connection.Route == ProviderRoute.OpenCodeGo
              ? await go.RevokeAsync(state.Credentials, timeout.Token)
              : await authentication.RevokeAsync(state.Registration, state.Credentials, timeout.Token);
        } catch (Exception) {
          revoked = false;
        }
      }
      using var held = await gate.AcquireAsync();
      storage.CompleteDisconnect(id, state.Generation);
      signInRequired.Remove(id);
      completion.TrySetResult(new(id, true, revoked));
    } catch (Exception failure) {
      completion.TrySetException(failure);
      _ = completion.Task.Exception;
    } finally {
      using var held = await gate.AcquireAsync();
      disconnects.Remove(id);
    }
  }

  // Caller holds the shared guard; callbacks and joins do not execute synchronously under it.
  private Task JoinConnectionWorkAsync(Guid connectionId) => Task.WhenAll(CancelRequestsAndDrainCatalogAsync(connectionId),
      signIns.CancelConnection(connectionId), ObserveCompletion(refreshes.GetValueOrDefault(connectionId)));

  private Task CancelRequestsAndDrainCatalogAsync(Guid connectionId) => Task.WhenAll(InvalidateConnectionRequests(connectionId),
      ObserveCompletion(catalogRefreshes.GetValueOrDefault(connectionId)?.Task));

  // Invalidate under the same guard as the binding change, even if the network request already finished.
  private Task InvalidateConnectionRequests(Guid connectionId) {
    if (catalogRefreshes.TryGetValue(connectionId, out var refresh))
      refresh.Invalidated = true;
    return requests.Cancel(connectionId);
  }

  // Admission uses local state only; the actual request may refresh credentials or fail remotely.
  private IEnumerable<ProviderState> AvailableProviders(IReadOnlyList<Guid>? connectionIds) {
    if (connectionIds is { Count: 0 })
      return [];

    HashSet<Guid>? allowed = connectionIds?.ToHashSet();
    DateTimeOffset now = DateTimeOffset.UtcNow;
    return storage.List().Where(connection => allowed?.Contains(connection.Id) != false)
        .Select(connection => storage.Get(connection.Id)).Where(state => CanUseWithoutSignIn(state, now));
  }

  private bool CanUseWithoutSignIn(ProviderState state, DateTimeOffset now) =>
      !RequiresSignIn(state) && CanUsePersistedState(state, now);

  internal static bool CanUsePersistedState(ProviderState state, DateTimeOffset now) {
    if (state.Disconnecting)
      return false;
    if (state.Connection.Authentication == AuthenticationMethod.None)
      return true;
    if (state.CredentialsFailure is not null || state.Credentials is not { RequiresSignIn: false } credentials)
      return false;

    return state.Connection.Authentication switch {
      AuthenticationMethod.ApiKey => !string.IsNullOrWhiteSpace(credentials.ApiKey),
      AuthenticationMethod.OAuth => HasPlanAccess(state) && (credentials.ExpiresAt > now.AddMinutes(1)
          ? !string.IsNullOrWhiteSpace(credentials.AccessToken)
          : state.Registration is not null && !string.IsNullOrEmpty(credentials.RefreshToken)),
      _ => false
    };
  }

  private void EnsureAvailable(ProviderState state) {
    if (state.Disconnecting)
      throw new ProviderOperationException(ProviderFailure.Disconnecting);
    if (state.Connection.Authentication != AuthenticationMethod.None)
      state.RequireCredentialsAvailable();
    if (RequiresSignIn(state))
      throw new ProviderOperationException(ProviderFailure.AuthenticationRequired);
  }

  private void RequireCurrentGrant(ProviderState snapshot) {
    ProviderState current = storage.Get(snapshot.Connection.Id);
    EnsureAvailable(current);
    if (current.Generation != snapshot.Generation)
      throw new ProviderOperationException(ProviderFailure.ConnectionChanged);
    if (current.Connection.Authentication != AuthenticationMethod.OAuth)
      return;
    if (current.Credentials is null || current.Credentials.RequiresSignIn)
      throw new ProviderOperationException(ProviderFailure.AuthenticationRequired);
    if (!HasPlanAccess(current))
      throw new ProviderOperationException(ProviderFailure.PlanAccessDenied);
    if (!current.Credentials.Scopes.ToHashSet(StringComparer.Ordinal).SetEquals(snapshot.Credentials!.Scopes) ||
        new Provider(current.Connection, requests).EndpointChanged(snapshot.Credentials, current.Credentials))
      throw new ProviderOperationException(ProviderFailure.ConnectionChanged);
  }

  private ProviderCredentialStatus CredentialStatus(ProviderState state) {
    bool unavailable = state.CredentialsFailure is not null;
    bool oauth = state.Connection.Authentication == AuthenticationMethod.OAuth;
    return new(state.Connection.Id, state.HasSavedCredentials,
        !unavailable && (state.Credentials?.RequiresSignIn == true || RequiresSignIn(state) || (oauth && state.Credentials is null)),
        state.Registration?.Email, state.Credentials?.ExpiresAt, oauth && !unavailable ? HasPlanAccess(state) : null,
        state.Disconnecting, unavailable);
  }

  private bool RequiresSignIn(ProviderState state) =>
      signInRequired.TryGetValue(state.Connection.Id, out long generation) && generation == state.Generation ||
      state.Connection.Route switch {
        ProviderRoute.GitHubCopilot => state.Registration is { } registration && copilotClientId != registration.ClientId ||
            state.Credentials is { } credentials && !GitHubCopilotAuthentication.HasGrant(credentials),
        ProviderRoute.OpenCodeGo => state.Credentials is not null && !HasPlanAccess(state),
        _ => false
      };

  private static bool HasPlanAccess(ProviderState state) => state.Credentials is { } credentials &&
      state.Connection.Route switch {
        ProviderRoute.GitHubCopilot => state.Registration is not null && GitHubCopilotAuthentication.HasGrant(credentials),
        ProviderRoute.OpenCodeGo => state.Connection.IsOpenCodeGo && OpenCodeGoAuthentication.HasGrant(state.Registration, credentials),
        ProviderRoute.ChatGpt => credentials.Scopes.Contains("resource.invoke", StringComparer.Ordinal) &&
            credentials.Scopes.Contains("chatgpt.tokens.use.direct", StringComparer.Ordinal),
        _ => false
      };

  private static async Task ObserveCompletion(Task? task) {
    if (task is null)
      return;
    try {
      await task;
    } catch (Exception) {
      // The original operation reports its failure; shutdown still joins its completed work.
    }
  }

  private void ThrowIfStopping() {
    ObjectDisposedException.ThrowIf(disposed, this);
    if (stopping)
      throw new InvalidOperationException("Provider management is stopping.");
  }

  private static string ResolveCopilotClientId(string? configured) {
    if (!string.IsNullOrWhiteSpace(configured))
      return configured.Trim();
    string? environment = Environment.GetEnvironmentVariable("URD_GITHUB_COPILOT_CLIENT_ID");
    return string.IsNullOrWhiteSpace(environment) ? GitHubCopilotAuthentication.DefaultClientId : environment.Trim();
  }

  private static string ValidateName(string name) {
    if (string.IsNullOrWhiteSpace(name) || name.Length > 120 || name.Any(char.IsControl))
      throw new ArgumentException("A connection name must be nonempty and at most 120 characters.", nameof(name));
    return name.Trim();
  }

  private static CustomProviderSettings ValidateCustom(CustomProviderSettings settings) {
    ArgumentNullException.ThrowIfNull(settings);
    if (settings.Api is not (LlmApi.OpenAIResponses or LlmApi.OpenAIChatCompletions) ||
        settings.Authentication is not (AuthenticationMethod.None or AuthenticationMethod.ApiKey))
      throw new ArgumentException("Select a supported API and either an API key or no authentication.", nameof(settings));
    Uri endpoint = settings.Endpoint;
    if (endpoint is null || !endpoint.IsAbsoluteUri || endpoint.Scheme is not ("http" or "https") ||
        endpoint.UserInfo.Length != 0 || endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0)
      throw new ArgumentException("An endpoint must be an HTTP(S) base URL without credentials, query or fragment.", nameof(settings));
    var normalized = new UriBuilder(endpoint) { Path = string.Concat(endpoint.AbsolutePath.TrimEnd('/'), '/') };
    return settings with { Name = ValidateName(settings.Name), Endpoint = normalized.Uri };
  }

  internal static bool SameBinding(ProviderConnection left, ProviderConnection right) =>
      left.Id == right.Id && left.Route == right.Route && left.Api == right.Api &&
      left.Endpoint == right.Endpoint && left.Authentication == right.Authentication;

  private sealed class CatalogRefreshWork(long generation) {
    internal long Generation { get; } = generation;
    internal TaskCompletionSource<ProviderModelCatalog> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task<ProviderModelCatalog> Task => Completion.Task;
    internal Guid? OperationId { get; set; }
    internal bool Invalidated { get; set; }
  }

  private sealed record CatalogRefreshHistoryEntry(ProviderModelRefreshOperation Result, long FinishedAt);

  private enum CatalogRefreshMode { RejectActive, ObserveActive, AfterSignIn }
}
