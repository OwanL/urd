using Microsoft.Extensions.AI;
using Urd.Core.Storage;
using Urd.Core.Security;
using Urd.Core.Context;
using Urd.Core.Execution;
using Urd.Core.Harness.Mcp;
using Urd.Core.Providers;
using Urd.Core.Preferences;
using Urd.Core.Tools;
using Urd.Core.Usage;

namespace Urd.Core.Sessions;

// Creates, discovers and opens sessions, keeping one live instance per opened session ID.
// Bounded subagent children are created here too: they are registered under the shutdown fence
// and unregistered again once their owning run settles and their disposable resources are gone.
public sealed partial class SessionManager : IAsyncDisposable, ISubagentRunner, IAgentQuestions, IUserQuestions {
  public ValueTask DisposeAsync() => new(ShutdownSessionsAsync());
  private readonly UrdStore store;
  private readonly Func<LlmSelection, LlmModel> getModel;
  private readonly PreferenceManager preferences;
  private readonly ModelSelector? modelSelector;
  private readonly string? fallbackWorkingDirectory;
  private readonly WebBrowser browser;
  private readonly AgentQuestions agentQuestions = new();
  private readonly SessionRegistry registry = new();
  private readonly SessionToolCatalog toolCatalog;
  private readonly BrowserViewerAncestry browserViewers;
  private readonly SubagentRuns subagentRuns;
  private readonly AgentRecipients recipients;
  internal BrowserSetupProgress BrowserProgress { get; }
  internal BrowserHost? BrowserHost { get; private set; }

  // Configure before publishing session routes or creating sessions.
  public void ConfigureBrowser(string dataRoot, IProfileSecretProtector? secretProtector = null) =>
      ConfigureBrowser(dataRoot, savedLoginFill: null, secretProtector);

  internal void ConfigureBrowser(string dataRoot, IBrowserLoginFill? savedLoginFill, IProfileSecretProtector? secretProtector = null) {
    if (BrowserHost is not null)
      throw new InvalidOperationException("Browser is already configured.");
    BrowserHost = new BrowserHost(dataRoot, sessionId => HasPendingUserQuestionAsync(sessionId),
        savedLoginFill: savedLoginFill, secretProtector: secretProtector, sites: store.BrowserSites);
    BrowserHost.Changed += OnBrowserChanged;
  }

  private void OnBrowserChanged(Guid owner) {
    if (browserViewers.OwningPrimary(owner) is { } primary)
      Notify(BrowserChanged, primary);
  }

  // Registry ancestry identifies live candidates; only persisted ancestry grants viewer access.
  internal Task<IReadOnlyList<Guid>?> BrowserViewerOwnersAsync(Guid primaryId, CancellationToken cancellation = default) =>
      browserViewers.OwnersAsync(primaryId, cancellation);

  internal async Task<PromptCacheSummary> ReadPromptCacheAsync(Guid sessionId, CancellationToken cancellation) {
    SessionBase? session = await registry.FindOpenAsync(sessionId, cancellation);
    return store.Usage.ReadPromptCache(sessionId, session?.PromptCache.ReadWarning());
  }

  public Guid BootId { get; } = Guid.NewGuid();

  internal Action<PromptDispatchFailure>? DispatchFailed { get; init; }
  internal Action<Guid, ToolArgumentRejection>? ReportToolRejection { get; init; }
  internal Action<OutputRecovery>? ReportOutputRecovery { get; init; }
  internal TimeProvider BackgroundResultClock { get; init; } = TimeProvider.System;

  public event Action<Guid>? SessionCreated;
  // SessionClosed reports each deleted identity for per-session resource cleanup.
  public event Action<Guid>? SessionClosed;
  internal event Action<Guid>? PrimarySessionClosed;
  internal event Action<Guid>? BrowserChanged;

  // Notices are host-wide, ephemeral facts about the shared browser's first-use install.
#pragma warning disable S3264 // BrowserSetupProgress invokes the subscribed callbacks.
  public event Action<BrowserProvisioningNotice>? BrowserProvisioningChanged;
#pragma warning restore S3264

  public SessionManager(UrdStore store, Func<ProviderConnection, IChatClient> createChatClient,
      AgentToolSettings? toolSettings = null, PreferenceManager? preferences = null, ModelSelector? modelSelector = null,
      IRemoteMcpTools? remoteMcpTools = null)
      : this(LlmModel.Borrow(createChatClient), store, toolSettings, preferences, modelSelector, remoteMcpTools) { }

  internal SessionManager(Func<LlmSelection, LlmModel> getModel, UrdStore store,
      AgentToolSettings? toolSettings = null, PreferenceManager? preferences = null, ModelSelector? modelSelector = null,
      IRemoteMcpTools? remoteMcpTools = null)
      : this(store, getModel, toolSettings, preferences, modelSelector, remoteMcpTools, [],
          Path.GetPathRoot(Environment.CurrentDirectory)) { }

  // Focused execution tests supply Urd-owned tools without composing shell processes.
  internal SessionManager(UrdStore store, Func<ProviderConnection, IChatClient> createChatClient,
      IReadOnlyList<AgentTool> tools, string workingDirectory, ModelSelector? modelSelector = null,
      Func<Guid, CancellationToken, Task>? beforeChildStart = null)
      : this(LlmModel.Borrow(createChatClient), store, tools, workingDirectory, modelSelector, beforeChildStart) { }

  internal SessionManager(Func<LlmSelection, LlmModel> getModel, UrdStore store,
      IReadOnlyList<AgentTool> tools, string workingDirectory, ModelSelector? modelSelector = null,
      Func<Guid, CancellationToken, Task>? beforeChildStart = null)
      : this(store, getModel, null, null, modelSelector, null, tools, Path.GetFullPath(workingDirectory), beforeChildStart) { }

  private SessionManager(UrdStore store, Func<LlmSelection, LlmModel> getModel,
      AgentToolSettings? toolSettings, PreferenceManager? preferences, ModelSelector? modelSelector,
      IRemoteMcpTools? remoteMcpTools, IReadOnlyList<AgentTool> injectedTools, string? fallbackWorkingDirectory,
      Func<Guid, CancellationToken, Task>? beforeChildStart = null) {
    ArgumentNullException.ThrowIfNull(store);
    ArgumentNullException.ThrowIfNull(getModel);
    this.store = store;
    this.getModel = getModel;
    BrowserProgress = new BrowserSetupProgress(() => BrowserProvisioningChanged);
    browser = new WebBrowser(progress: BrowserProgress);
    this.preferences = preferences ?? new PreferenceManager(store);
    this.modelSelector = modelSelector;
    RemoteMcpTools = remoteMcpTools;
    this.fallbackWorkingDirectory = fallbackWorkingDirectory;
    browserViewers = new BrowserViewerAncestry(store, registry);
    subagentRuns = new SubagentRuns(store, this.preferences, modelSelector, agentQuestions, registry, CreateChild, CloseBrowserOwnerAsync,
        beforeChildStart);
    recipients = new AgentRecipients(store, agentQuestions, registry);
    toolCatalog = new SessionToolCatalog(toolSettings, browser, () => BrowserHost,
        Array.AsReadOnly(injectedTools.ToArray()), this);
  }

  public Task<PrimarySession> CreatePrimaryAsync() => CreatePrimaryAsync(null);

  internal async Task<PrimarySession> CreatePrimaryAsync(string? directory) {
    if (directory is not null && !toolCatalog.ProvidesWorkingDirectory)
      throw new ArgumentException("Working directories are unavailable.", nameof(directory));
    var requested = directory is null ? null : WorkingDirectorySelection.Open(directory);
    PrimarySession session = await registry.RunOpenAsync(() => {
      // Session defaults are captured once; later preference changes apply to new sessions.
      UserPreferences defaults = preferences.Read(fallbackWorkingDirectory);
      string? workingDirectory = toolCatalog.ProvidesWorkingDirectory ? requested?.CheckRules(defaults) ?? defaults.WorkingDirectory : null;
      SessionRecord record = store.Sessions.CreatePrimary(Guid.NewGuid(), workingDirectory, defaults.SubagentProviderConnectionIds);
      return registry.TrackPrimary(CreateSession(record));
    });
    Notify(SessionCreated, session.Id);
    return session;
  }

  public Task<PrimarySession> GetPrimaryAsync(Guid sessionId) => registry.RunOpenAsync(() =>
      FindPrimary(sessionId, rejectChild: true)
          ?? throw new KeyNotFoundException($"Session '{sessionId}' does not exist."));

  // Cancellation applies only before close is admitted; then Core owns deletion and cleanup.
  public async Task<SessionCloseStatus> ClosePrimaryAsync(Guid sessionId, CancellationToken cancellation = default) {
    if (sessionId == Guid.Empty)
      throw new ArgumentException("Session ID cannot be empty.", nameof(sessionId));

    PrimarySession? session = await registry.RunOpenAsync(() => FindPrimary(sessionId, rejectChild: false), cancellation);
    if (session is null)
      return SessionCloseStatus.NotFound;

    (SessionCloseStatus result, IReadOnlyList<Guid>? deletedSessions) =
        await session.CloseIfIdleAsync(registry.ThrowIfShuttingDown, cancellation);
    if (result == SessionCloseStatus.Closed) {
      foreach (Guid deletedSession in deletedSessions!)
        Notify(SessionClosed, deletedSession);
      Notify(PrimarySessionClosed, sessionId);
      // Keep ownership until cleanup succeeds, so racing shutdown can join it too.
      try {
        await Task.WhenAll(session.KillProcessesAsync(), CloseBrowserOwnerAsync(sessionId));
        session.CompleteCloseCleanup(null);
      } catch (Exception failure) {
        session.CompleteCloseCleanup(failure);
        throw;
      }
      await registry.UntrackPrimaryAsync(sessionId);
    }
    return result;
  }

  internal (string Day, long Count) ReadClosedToday() => store.ReadClosedToday();

  // Caller holds the registry lock. A closed handle can still be retained for process cleanup.
  private PrimarySession? FindPrimary(Guid sessionId, bool rejectChild) {
    if (registry.FindPrimary(sessionId) is { } cached)
      return cached.IsClosed ? null : cached;

    SessionRecord? record = store.Sessions.Read(sessionId);
    if (record is null)
      return null;
    if (record.Kind == SessionKind.Primary)
      return registry.TrackPrimary(CreateSession(record));
    if (rejectChild)
      throw new InvalidOperationException($"Session '{sessionId}' is a subagent session, not a primary session.");
    return null;
  }

  public async Task<IReadOnlyList<Guid>?> SetSubagentProvidersAsync(Guid sessionId, IReadOnlyList<Guid>? connectionIds,
      CancellationToken cancellation = default) {
    Guid[]? normalized = PreferenceManager.NormalizeSubagentProviders(connectionIds);
    return await registry.RunOpenForPrimaryTreeAsync<IReadOnlyList<Guid>?>(sessionId, () => {
      store.Sessions.SetSubagentProviders(sessionId, normalized);
      return normalized;
    }, cancellation);
  }

  // Called once after host recovery. Only known-undispatched prompts are eligible; a saved
  // interruption remains held until an explicit Continue or End.
  internal async Task OpenPromptQueuesAsync(CancellationToken cancellation) {
    foreach (Guid id in store.PromptQueue.ReadWaitingSessions()) {
      cancellation.ThrowIfCancellationRequested();
      PrimarySession? session = await registry.RunOpenAsync(() => FindPrimary(id, rejectChild: false), cancellation);
      if (session is not null)
        await session.OpenPromptQueueAsync();
    }
  }

  // Discovers saved identities without opening handles or starting execution.
  public Task<SessionIdPage> ListPrimaryIdsAsync(string? cursor = null, CancellationToken cancellationToken = default) =>
      registry.RunOpenAsync(() => {
        cancellationToken.ThrowIfCancellationRequested();
        return store.Sessions.ListPrimaryIds(cursor);
      }, cancellationToken);

  Task<IReadOnlyList<LiveAgent>> ISubagentRunner.ListLiveAgentsAsync(CancellationToken cancellation) =>
      recipients.ListLiveAgentsAsync(cancellation);

  // Fences new work, then interrupts and drains the live trees. Cancellation abandons only
  // this wait. The caller still owns the store and client.
  public async Task ShutdownSessionsAsync(CancellationToken waitCancellation = default) {
    (TaskCompletionSource shutdown, Task<SessionBase[]>? sessionsToStop) = await registry.BeginShutdownAsync();

    // Start outside the registry lock: cancellation callbacks may reenter the manager.
    if (sessionsToStop is not null)
      _ = StopSessionsAsync(sessionsToStop, shutdown);

    await shutdown.Task.WaitAsync(waitCancellation);
  }

  private async Task StopSessionsAsync(Task<SessionBase[]> sessionsToStop, TaskCompletionSource shutdown) {
    var failures = new List<Exception>();
    // A reserved child may still be publishing. This belongs to shutdown, not any caller's wait.
    await JoinAsync(sessionsToStop);
    if (failures.Count != 0) {
      PublishOutcome();
      return;
    }
    SessionBase[] sessions = await sessionsToStop;
    // Fence every handle before a Stop callback can submit a user message to another session.
    await JoinAsync(Task.WhenAll(sessions.Select(session => session.StopAcceptingUserMessagesAsync())));
    await JoinAsync(InterruptRunningTreesAsync(sessions));
    agentQuestions.CloseAll();
    await JoinAsync(Task.WhenAll(sessions.Select(session => session.StopExecutionAsync())));
    await JoinAsync(Task.WhenAll(sessions.Select(session => session.JoinSnoozeCleanupAsync())));
    await JoinAsync(Task.WhenAll(sessions.Select(session => session.JoinCloseCleanupAsync())));
    // Ordinary Stop preserves earlier survivors; backend shutdown kills them only after work drains.
    await JoinAsync(Task.WhenAll(sessions.Select(session => session.KillProcessesAsync())));
    await JoinAsync(browser.DisposeAsync().AsTask());
    if (BrowserHost is { } browserHost)
      await JoinAsync(browserHost.DisposeAsync().AsTask());
    PublishOutcome();

    void PublishOutcome() {
      if (failures.Count == 0)
        shutdown.TrySetResult();
      else {
        shutdown.TrySetException(new AggregateException("Session shutdown failed.", failures));
        _ = shutdown.Task.Exception; // Observed even if every caller cancelled its wait.
      }
    }

    async Task JoinAsync(Task pending) {
      try {
        await pending;
      } catch (Exception failure) {
        failures.Add(pending.Exception ?? failure);
      }
    }
  }

  public async Task<StartingResourceCatalog> ReadStartingResourcesAsync(CancellationToken cancellation = default) {
    IChatProcesses? processes = null;
    (UserPreferences defaults, ToolCatalog catalog) = await registry.RunOpenAsync(() => {
      UserPreferences defaults = preferences.Read(fallbackWorkingDirectory);
      ToolCatalog catalog = toolCatalog.Create(SessionKind.Primary, new PendingToolCalls(), true, Guid.Empty, out processes);
      return (defaults, catalog);
    }, cancellation);
    // Catalog construction starts no processes; still dispose its empty shell owner.
    await using var catalogProcesses = processes;
    var (skills, instructions) = await store.InstructionDiscovery.FindMetadataAsync(
        defaults.WorkingDirectory!, defaults.SourceIgnores, cancellation);
    return new(catalog.Tools.Select(tool => new StartingResourceOption(tool.Name, tool.Name)).ToArray(),
        skills.Select(skill => new StartingResourceOption(skill.Identity, skill.Name)).ToArray(),
        instructions.Select(path => new StartingResourceOption(path, path)).ToArray());
  }

  private PrimarySession CreateSession(SessionRecord record) {
    var pending = new PendingToolCalls();
    ToolCatalog catalog = toolCatalog.Create(SessionKind.Primary, pending, record.WorkingDirectory is not null, record.Id, out IChatProcesses? processes);
    return new PrimarySession(record, store, getModel, catalog, processes, pending, preferences, modelSelector, this);
  }

  private SubagentSession CreateChild(SessionRecord record, int depth, ModelBucket bucket) {
    var pending = new PendingToolCalls();
    ToolCatalog catalog = toolCatalog.Create(SessionKind.Subagent, pending, record.WorkingDirectory is not null, record.Id, out IChatProcesses? processes);
    return new SubagentSession(record, store, getModel, bucket, catalog, processes, pending, preferences, modelSelector, this, depth);
  }

  Task<SubagentRunResult> ISubagentRunner.RunSubagentAsync(HarnessToolContext caller, SubagentRunRequest request,
      CancellationToken cancellation) => subagentRuns.RunSubagentAsync(caller, request, cancellation);

  Task<AgentQuestionResult> IAgentQuestions.AskAgentAsync(HarnessToolContext caller, string recipient,
      string prompt, bool wake, CancellationToken cancellation) => recipients.AskAgentAsync(caller, recipient, prompt, wake, cancellation);

  bool IAgentQuestions.AnswerAgent(HarnessToolContext caller, string answer) => recipients.AnswerAgent(caller, answer);

  Task<string> IUserQuestions.AskUserAsync(HarnessToolContext caller, string question, string? context,
      IReadOnlyList<string> answers, CancellationToken cancellation) =>
      AskUserAsync(caller, question, context, answers, cancellation);

  internal Task<bool> IsSubagentLiveAsync(Guid sessionId) => registry.IsChildAsync(sessionId);
  private Task CloseBrowserOwnerAsync(Guid ownerId) => BrowserHost?.CloseOwnerAsync(ownerId) ?? Task.CompletedTask;

  // Live-handle seam for hosting-free tests: injects children without starting execution.
  internal SessionRegistry Registry => registry;

  internal AgentQuestions Questions => agentQuestions;
  internal IRemoteMcpTools? RemoteMcpTools { get; }

  // The lifecycle transition is durable before subscribers see it.
  private static void Notify(Action<Guid>? callbacks, Guid sessionId) {
    if (callbacks is null)
      return;

    foreach (Delegate callback in callbacks.GetInvocationList()) {
      try {
        ((Action<Guid>)callback)(sessionId);
      } catch (Exception) {
        // Subscriber failures cannot undo an already committed change.
      }
    }
  }
}
