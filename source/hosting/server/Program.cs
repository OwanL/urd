using System.Net;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Console;
using Urd.Core.Providers;
using Urd.Core.Preferences;
using Urd.Core.Security;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Urd.Core.Tools;
using Urd.Core.Usage;

namespace Urd.Server;

// Owns the local process boundary: database lease, Core composition, HTTP and their ordered shutdown.
internal static class Program {
  public static async Task<int> Main(string[] args) {
    if (ProfileDiscovery.Supported && args is [SqlReader.Argument, var pid, var fd] &&
        int.TryParse(pid, out int parent) && int.TryParse(fd, out int leaseFd))
      return await SqlReader.RunAsync(parent, leaseFd);
    if (args is ["--cli", ..])
      return await CommandLine.RunAsync(args[1..]);
    if (OperatingSystem.IsLinux() && LinuxShellSupervisor.TryRun(args, out int supervisorExitCode))
      return supervisorExitCode;
    if (OperatingSystem.IsMacOS() && args is [MacShellJob.Argument, var pipe, var id] && Guid.TryParseExact(id, "N", out var job))
      return await MacShellJob.RunAsync(pipe, job);
    if (BuildHost.TryRun(args, out int hostExitCode))
      return hostExitCode;
    ServerOptions options;
    try {
      options = ServerOptions.Parse(args);
    } catch (ArgumentException failure) {
      await Console.Error.WriteLineAsync(failure.Message);
      await Console.Error.WriteLineAsync("Usage: Urd.Server --data-root <absolute directory> --port <0..65535> [--git-bash <absolute executable>] [--launcher-pipe <name>] [--no-tray]");
      return 2;
    }

    using var stopping = new CancellationTokenSource();
    Task hostMonitor = BuildParentMonitor.StopWhenHostExitsAsync(stopping);
    IDisposable? tray = null;
    StreamWriter? launchLog = null;
    TextWriter originalError = Console.Error;
    try {
      if (stopping.IsCancellationRequested)
        return 0;
      if (options.LauncherPipe is not null) {
        Directory.CreateDirectory(options.DataRoot);
        launchLog = new StreamWriter(new FileStream(Path.Combine(options.DataRoot, "server.log"),
            FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
        Console.SetError(launchLog);
      }
      return await RunServerAsync(options, (origin, lanHosting) => {
        Console.Out.WriteLine(JsonSerializer.Serialize(new {
          @event = "urd-ready",
          origin = origin.GetLeftPart(UriPartial.Authority)
        }));
        if (options.ShowTray && OperatingSystem.IsWindowsVersionAtLeast(6, 1)) {
          VsCodeSidebar? sidebar = options.LauncherPipe is null ? null
              : VsCodeSidebar.ForCopy(AppContext.BaseDirectory, options.DataRoot);
          tray = ServerTray.Show(options.DataRoot, origin, lanHosting, stopping.Cancel, sidebar, stopping.Token);
        }
      }, stopping.Token, warmInstructions: true);
    } catch (Exception failure) {
      await Console.Error.WriteLineAsync(failure.ToString());
      return 1;
    } finally {
      await stopping.CancelAsync();
      await hostMonitor;
      tray?.Dispose();
      if (launchLog is not null) {
        Console.SetError(originalError);
        await launchLog.DisposeAsync();
      }
    }
  }

  internal static Task<int> RunServerAsync(ServerOptions options, Action<Uri, LanHosting> onReady, CancellationToken stopping,
      bool warmInstructions = false) =>
      RunServerAsync(options, onReady, null, stopping, warmInstructions: warmInstructions);

  // Production borrows provider-managed clients. Tests may supply an owned client;
  // the run disposes it only after successful drain, never through a session.
  internal static async Task<int> RunServerAsync(ServerOptions options, Action<Uri, LanHosting> onReady, Func<IChatClient>? createClient,
      CancellationToken stopping, Func<UrdStore, Func<Uri>, ProviderManager>? createProviders = null,
      bool warmInstructions = false, IProfileKeyVault? keyVault = null, IProfileSecretProtector? testProfileProtector = null,
      Func<string, Func<Task<int>>, Action, BuildManagement>? createBuildManagement = null) {
    ArgumentNullException.ThrowIfNull(options);
    ArgumentNullException.ThrowIfNull(onReady);
    Directory.CreateDirectory(options.DataRoot);
    // Keep the file, not a stale PID. The OS releases exclusive ownership when this handle/process exits.
    // A portable start must not slip between a host's old and new children.
    FileStream? portableLease = null, directoryLock = null;
    bool standalone;
    string? hostState;
    try {
      if (options.Portable)
        portableLease = ProfileLease.Acquire(Path.Combine(options.DataRoot, "urd-host.lock"));
      directoryLock = ProfileLease.Acquire(Path.Combine(options.DataRoot, "urd.lock"));
      hostState = !options.Portable && createBuildManagement is null ? BuildManagement.SupervisedStatePath() : null;
      standalone = StandaloneLaunch.Begin(options, hostState);
    } catch (Exception failure) {
      if (directoryLock is not null)
        await directoryLock.DisposeAsync();
      if (portableLease is not null)
        await portableLease.DisposeAsync();
      if (options.Portable && directoryLock is null && failure is IOException error && ProfileLease.IsBusy(error)) {
        await Console.Error.WriteLineAsync("This Urd profile is already in use. Use the running copy or stop it before starting another.");
        return 1;
      }
      throw;
    }
    var errorLog = new ServerErrorLog(options.DataRoot);
    var systemdCredential = keyVault is null && testProfileProtector is null ? SystemdProfileCredential.Detect() : null;
    var profileSecrets = testProfileProtector is not null ? new ProfileSecrets(testProfileProtector)
        : new ProfileSecrets(keyVault ?? new NativeProfileKeyVault(), options.DataRoot, systemd: systemdCredential);
    using var profileQueueCancellation = new CancellationTokenSource();
    Task profileQueueWake = Task.CompletedTask;
    UrdStore? store = null;
    IChatClient? client = null;
    SessionManager? manager = null;
    ProviderManager? providers = null;
    McpConnections? mcp = null;
    ModelPriceCatalog? prices = null;
    SessionEventHub? eventHub = null;
    SessionMetricsPublisher? sessionMetrics = null;
    TranscriptSyncPublisher? transcriptSync = null;
    WebApplication? app = null;
    LanHosting? lanHosting = null;
    LauncherPipe? launcherPipe = null;
    BuildManagement? buildManagement = null;
    Uri? servedOrigin = null;
    var diagnostics = new ResponseDiagnostics(errorLog.Write);
    ExceptionDispatchInfo? runFailure = null;
    try {
      string databasePath = Path.Combine(options.DataRoot, "urd.sqlite");
      store = UrdStore.Open(databasePath, profileSecrets);
      if (standalone && store.ProfileSecrets.ReadKeyBinding()?.Backend == ProfileKeyBackend.SystemdCredentialV1)
        throw new InvalidOperationException("Use the service manager for a systemd credential profile.");
      store.RecoverInterruptedExecutions();
      if (createClient is not null)
        client = createClient() ?? throw new InvalidOperationException("The client factory returned no client.");
      Uri CallbackUri() => new(Volatile.Read(ref servedOrigin)
          ?? throw new InvalidOperationException("The server is not ready."), "/auth/callback");
      if (createClient is null && createProviders is null)
        prices = ModelPriceCatalog.Open(options.DataRoot);
      providers = createProviders?.Invoke(store, CallbackUri) ?? new ProviderManager(store, CallbackUri, prices,
          diagnostics.Report);
      var preferences = new PreferenceManager(store);
      if (warmInstructions)
        store.WarmInstructionResources();
      var environmentNames = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
      AgentToolSettings? tools = null;
      CommandSetup? commandSetup = null;
      if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS() || options.GitBashPath is not null) {
        string? intent = Environment.GetEnvironmentVariable("URD_PORTABLE_START");
        if (intent is not null)
          Environment.SetEnvironmentVariable("URD_PORTABLE_START", null);
        var environment = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
            .Where(entry => !environmentNames.Equals((string)entry.Key, SystemdProfileCredential.EnrollmentVariable))
            .ToDictionary(entry => (string)entry.Key, entry => (string)entry.Value!, environmentNames);
        if (ProfileDiscovery.Supported)
          environment[ProfileCommand.RootVariable] = options.DataRoot;
        commandSetup = CommandSetup.Prepare(environment, intent);
        tools = new AgentToolSettings(options.GitBashPath, environment);
      }
      mcp = new McpConnections(store, () => new Uri(Volatile.Read(ref servedOrigin)
          ?? throw new InvalidOperationException("The server is not ready."), "/mcp/auth/callback"), options.DataRoot,
          profileSecrets: profileSecrets);
      var models = new ModelSelector(providers);
      manager = new SessionManager(client is { } supplied ? selection => new(selection, supplied) : providers.GetModel, store,
          tools, preferences, models, mcp) {
        ReportOutputRecovery = diagnostics.Report,
        ReportToolRejection = diagnostics.Report,
        DispatchFailed = failure => errorLog.Write("prompt-dispatch-uncertain", failure)
      };
      var logins = new BrowserLogins(OperatingSystem.IsWindows()
          ? new WindowsBrowserLoginStore(options.DataRoot) : store.BrowserLogins);
      manager.ConfigureBrowser(options.DataRoot, logins, profileSecrets);
      sessionMetrics = new SessionMetricsPublisher(store.Snapshots.ReadMetricsBatch, store.Usage.ReadLifetimeTotals,
          (session, cancellation) => session.ReadMetricsAsync(cancellation), id => store.ReadUsage(id, detail: false),
          (id, failure) => errorLog.Write("session-metrics-read", new { session = id, error = failure.GetType().Name }));
      store.Usage.Changed += sessionMetrics.InvalidateUsage;
      transcriptSync = new TranscriptSyncPublisher(store, manager,
          (id, failure) => errorLog.Write("transcript-sync-read", new { session = id, error = failure.GetType().Name }));
      eventHub = new SessionEventHub(manager, sessionMetrics, transcriptSync);
      providers.HealthAttention += eventHub.ProviderHealthAttention;
      providers.SignedIn += eventHub.ProfileConfigurationChanged;
      providers.CatalogRefreshed += eventHub.ProfileConfigurationChanged;
      mcp.Connected += eventHub.ProfileConfigurationChanged;
      var lanAccess = new LanAccess();
      Action requestShutdown = () => app?.Lifetime.StopApplication();
      buildManagement = createBuildManagement is null
          ? new BuildManagement(options.DataRoot, manager.CountActiveSessionsAsync, requestShutdown, hostState)
          : createBuildManagement(options.DataRoot, manager.CountActiveSessionsAsync, requestShutdown);
      app = CreateApplication([IPAddress.Loopback], options.Port, manager, providers, eventHub, preferences, store,
          () => Volatile.Read(ref servedOrigin), lanAccess, errorLog, buildManagement, lan: false, logins);
      app.MapMcpConnections(mcp);
      app.MapLanHosting(() => lanHosting, () => Volatile.Read(ref servedOrigin));
      app.MapVsCode(VsCodeSidebar.ForLinuxDesktop(options), () => Volatile.Read(ref servedOrigin));
      app.MapProfileSecrets(profileSecrets);
      var shutdownRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      using var lifetimeStop = app.Lifetime.ApplicationStopping.Register(() => shutdownRequested.TrySetResult());
      using var callerStop = stopping.Register(app.Lifetime.StopApplication);
      await app.StartAsync(stopping);
      IServerAddressesFeature addresses = app.Services.GetRequiredService<IServer>()
          .Features.Get<IServerAddressesFeature>() ?? throw new InvalidOperationException("The server has no bound address.");
      var origin = new Uri(addresses.Addresses.Single());
      lanHosting = new LanHosting(lanAccess, origin.Port, () => LanAccess.AvailableAddresses(), async available => {
        IDisposable? mcpPause = null;
        WebApplication? lanApp = null;
        try {
          mcpPause = mcp.PauseAgentToolsForLan();
          lanApp = CreateApplication(available, origin.Port, manager, providers, eventHub,
              preferences, store, () => Volatile.Read(ref servedOrigin), lanAccess, errorLog, buildManagement, lan: true, logins);
          lanApp.MapProfileSecrets(profileSecrets, readOnly: true);
          await lanApp.StartAsync(stopping);
          return new LanListener(lanApp, mcpPause);
        } catch {
          try {
            if (lanApp is not null)
              await lanApp.DisposeAsync();
          } finally {
            mcpPause?.Dispose();
          }
          throw;
        }
      }, preferences.SetLanHostingEnabled, preferences.Read().LanHostingEnabled);
      if (preferences.Read().LanHostingEnabled)
        await lanHosting.RestoreAsync();
      Volatile.Write(ref servedOrigin, origin);
      await manager.OpenPromptQueuesAsync(stopping);
      if (testProfileProtector is null) {
        profileSecrets.Start(store.ProfileSecrets);
        profileQueueWake = WakeProfilePromptQueuesAsync(profileSecrets, manager, errorLog, profileQueueCancellation.Token);
      }
      if (options.LauncherPipe is not null)
        launcherPipe = new LauncherPipe(options.LauncherPipe, origin);
      stopping.ThrowIfCancellationRequested();
      var operations = new ProfileOperations(options.DataRoot, eventHub.ProfileConfigurationChanged,
          new DiagnosticCommands(options.DataRoot, origin, buildManagement, store, profileSecrets),
          new ProviderCommands(providers, preferences), new SettingsCommands(preferences, store, manager),
          new McpCommands(mcp), new SessionCommands(manager, store, models, preferences), new SessionTranscriptCommands(manager));
      await using var discovery = ProfileDiscovery.Listen(options.DataRoot, directoryLock, origin.Port,
          operations, app.Lifetime.ApplicationStopping);
      stopping.ThrowIfCancellationRequested();
      if (standalone && commandSetup is not null && StandaloneLaunch.DefaultProfile(options.DataRoot))
        commandSetup.Install();
      stopping.ThrowIfCancellationRequested();
      launcherPipe?.Ready();
      onReady(origin, lanHosting);
      if (launcherPipe is null)
        await shutdownRequested.Task;
      else {
        Task completed = await Task.WhenAny(shutdownRequested.Task, launcherPipe.Completion);
        await completed;
      }
    } catch (OperationCanceledException) when (stopping.IsCancellationRequested ||
        app?.Lifetime.ApplicationStopping.IsCancellationRequested == true) {
      // Stopping during startup still requires draining any partially started host below.
    } catch (Exception failure) {
      runFailure = ExceptionDispatchInfo.Capture(failure);
    }

    await profileQueueCancellation.CancelAsync();
    profileSecrets.StopInitialization();
    if (lanHosting is not null) {
      try {
        await lanHosting.DisposeAsync();
      } catch (Exception failure) {
        runFailure = ExceptionDispatchInfo.Capture(runFailure is null ? failure :
            new AggregateException(runFailure.SourceException, failure));
      }
    }
    Volatile.Write(ref servedOrigin, null);
    if (providers is not null && eventHub is not null) {
      providers.HealthAttention -= eventHub.ProviderHealthAttention;
      providers.SignedIn -= eventHub.ProfileConfigurationChanged;
      providers.CatalogRefreshed -= eventHub.ProfileConfigurationChanged;
    }
    if (mcp is not null && eventHub is not null)
      mcp.Connected -= eventHub.ProfileConfigurationChanged;
    eventHub?.Dispose();
    if (sessionMetrics is not null && store is not null)
      store.Usage.Changed -= sessionMetrics.InvalidateUsage;
    Task drained = Task.WhenAll(profileQueueWake,
        manager?.ShutdownSessionsAsync(CancellationToken.None) ?? Task.CompletedTask,
        sessionMetrics?.DisposeAsync().AsTask() ?? Task.CompletedTask,
        transcriptSync?.DisposeAsync().AsTask() ?? Task.CompletedTask,
        providers?.ShutdownAsync() ?? Task.CompletedTask,
        mcp?.ShutdownAsync() ?? Task.CompletedTask,
        prices?.DisposeAsync().AsTask() ?? Task.CompletedTask,
        launcherPipe?.DisposeAsync().AsTask() ?? Task.CompletedTask,
        app?.StopAsync(CancellationToken.None) ?? Task.CompletedTask);
    try {
      await drained;
    } catch (Exception failure) {
      Exception[] failures = runFailure is null ? [drained.Exception ?? failure]
          : [runFailure.SourceException, drained.Exception ?? failure];
      // Failed waits are not a disposal barrier. Main reports failure and exits, without forcing cleanup.
      throw new AggregateException("Server shutdown failed; owned resources were not disposed.", failures);
    }

    if (app is not null)
      await app.DisposeAsync();
    providers?.Dispose();
    client?.Dispose();
    profileSecrets.Dispose();
    await using (directoryLock)
    await using (portableLease) {
      int code;
      try {
        if (buildManagement is not null)
          await buildManagement.DisposeAsync();
        runFailure?.Throw();
        code = store is null || buildManagement is null ? 0 : buildManagement.FinishShutdown(store);
      } finally {
        try {
          store?.Dispose();
        } finally {
          await diagnostics.DrainAsync();
          errorLog.Close();
        }
      }
      return code;
    }
  }

  private static async Task WakeProfilePromptQueuesAsync(ProfileSecrets secrets, SessionManager manager,
      ServerErrorLog errorLog, CancellationToken stopping) {
    try {
      await secrets.WhenAvailable.WaitAsync(stopping);
      await manager.OpenPromptQueuesAsync(stopping);
    } catch (OperationCanceledException) when (stopping.IsCancellationRequested) {
      // Shutdown does not wait for native key access.
    } catch (Exception failure) {
      errorLog.Write("profile-secrets-prompt-queues", new { error = failure.GetType().Name });
    }
  }

  private static WebApplication CreateApplication(IReadOnlyList<IPAddress> addresses, int port, SessionManager manager,
      ProviderManager providers, SessionEventHub eventHub, PreferenceManager preferences, UrdStore store,
      Func<Uri?> servedOrigin, LanAccess lanAccess, ServerErrorLog errorLog, BuildManagement buildManagement,
      bool lan, BrowserLogins logins) {
    // No default appsettings/environment/URL providers: Kestrel configuration can otherwise add listeners.
    WebApplicationBuilder builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions {
      ApplicationName = typeof(Program).Assembly.GetName().Name,
      ContentRootPath = AppContext.BaseDirectory,
      EnvironmentName = Environments.Production
    });
    builder.WebHost.UseKestrelCore().ConfigureKestrel(kestrel => {
      foreach (IPAddress address in addresses)
        kestrel.Listen(address, port, listener => listener.Protocols = HttpProtocols.Http1);
      kestrel.Limits.MaxRequestBodySize = 128 * 1024;
    });
    builder.Host.UseConsoleLifetime(lifetime => lifetime.SuppressStatusMessages = true);
    builder.Services.AddRouting();
    builder.Services.AddResponseCompression(options =>
        options.MimeTypes = ResponseCompressionDefaults.MimeTypes.Concat(["text/event-stream"]));
    builder.Services.Replace(ServiceDescriptor.Singleton<IResponseCompressionProvider, EventStreamResponseCompressionProvider>());
    builder.Services.ConfigureHttpJsonOptions(json => {
      json.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false));
      json.SerializerOptions.RespectRequiredConstructorParameters = true;
      json.SerializerOptions.RespectNullableAnnotations = true;
    });
    builder.Services.Configure<HostOptions>(host => host.ShutdownTimeout = Timeout.InfiniteTimeSpan);
    builder.Logging.AddSimpleConsole(console => console.SingleLine = true);
    builder.Logging.SetMinimumLevel(LogLevel.Warning);
    builder.Services.Configure<ConsoleLoggerOptions>(console => console.LogToStandardErrorThreshold = LogLevel.Trace);
    WebApplication app = builder.Build();
    app.Use(next => new HttpErrorLogging(next, errorLog, lan).InvokeAsync);
    app.Use(next => new LocalBrowserGate(next, servedOrigin, lanAccess).InvokeAsync);
    app.UseResponseCompression();
    app.UseWebSockets();
    if (Directory.Exists(Path.Combine(AppContext.BaseDirectory, "wwwroot"))) {
      app.UseDefaultFiles();
      app.UseStaticFiles(new StaticFileOptions {
        OnPrepareResponse = context => {
          bool asset = context.Context.Request.Path.StartsWithSegments("/assets");
          context.Context.Response.Headers.CacheControl = asset ? "public, max-age=31536000, immutable" : "no-store";
          context.Context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        }
      });
    }
    app.MapMethods("/health", [HttpMethods.Get, HttpMethods.Head], (HttpContext context) =>
        context.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == true
            ? Results.BadRequest() : Results.NoContent());
    app.MapSessions(manager);
    app.MapWorkspaceTabs(store, eventHub);
    app.MapBrowserViewer(manager, logins);
    app.MapFiles();
    app.MapEvents(manager, eventHub);
    app.MapProviders(providers, preferences, store);
    app.MapPreferences(preferences, manager);
    app.MapSetup(store);
    app.MapUsage(store, manager);
    app.MapBuildRoutes(buildManagement);
    return app;
  }

  private sealed class LanListener(WebApplication app, IDisposable mcpPause) : IAsyncDisposable {
    public async ValueTask DisposeAsync() {
      using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
      try {
        await app.StopAsync(timeout.Token);
      } catch (OperationCanceledException) when (timeout.IsCancellationRequested) {
        await Console.Error.WriteLineAsync("LAN hosting stop timed out; closing remaining connections.");
      } finally {
        try {
          await app.DisposeAsync();
        } finally {
          // LAN admission is already closed before the listener is disposed.
          mcpPause.Dispose();
        }
      }
    }
  }
}
