using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Urd.Server;

internal static class BuildHost {
  private const string RestartReason = "Host restarted during unconfirmed trial";

  internal static bool TryRun(string[] args, out int exitCode) {
    exitCode = 0;
    if (args.Length == 0 || args[0] != "--host")
      return false;
    try {
      var options = BuildHostOptions.Parse(args);
      if (OperatingSystem.IsWindows() && options.GitBash is null)
        options = options with { GitBash = Urd.Launcher.PortableGit.ResolveBash() };
      using var stopping = new CancellationTokenSource();
      using var terminate = OperatingSystem.IsWindows() ? null : PosixSignalRegistration.Create(PosixSignal.SIGTERM, context => {
        context.Cancel = true;
        stopping.Cancel();
      });
      using var interrupt = OperatingSystem.IsWindows() ? null : PosixSignalRegistration.Create(PosixSignal.SIGINT, context => {
        context.Cancel = true;
        stopping.Cancel();
      });
      void StopOnConsoleInterrupt(object? sender, ConsoleCancelEventArgs e) {
        e.Cancel = true;
        stopping.Cancel();
      }
      if (OperatingSystem.IsWindows())
        Console.CancelKeyPress += StopOnConsoleInterrupt;
      try {
        exitCode = RunAsync(options, stopping.Token).GetAwaiter().GetResult();
      } finally {
        if (OperatingSystem.IsWindows())
          Console.CancelKeyPress -= StopOnConsoleInterrupt;
      }
    } catch (Exception failure) {
      Console.Error.WriteLine($"Build host: {failure.Message}");
      exitCode = 1;
    }
    return true;
  }

  internal static async Task<int> RunAsync(BuildHostOptions options, CancellationToken stopping = default) {
    Directory.CreateDirectory(options.DataRoot);
    Directory.CreateDirectory(Path.GetDirectoryName(options.StatePath)!);
    using var hostLease = ProfileLease.Acquire(Path.Combine(options.DataRoot, "urd-host.lock"));
    StandaloneLaunch.RejectResume();
    bool firstRun = HostRecovery.Check(options.DataRoot, options.StatePath);
    using var stateLease = new FileStream(options.StatePath + ".host.lock",
        FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    var store = new BuildHostStateStore(options.StatePath);
    string? hostId = HostBuildId(options.BuildsRoot);
    if (firstRun) {
      IReadOnlyList<BuildEntry> builds = BuildCatalog.ListBuilds(options.BuildsRoot);
      string? initial = hostId ?? (builds.Count > 0 ? builds[0].BuildId : null);
      store.Update(state => state.CurrentBuildId is not null ? state : state with {
        CurrentBuildId = initial ?? throw new InvalidOperationException("No valid build is available.")
      });
    }
    HostRecovery.Bind(options.DataRoot, options.StatePath, managed: !options.Standalone);
    BuildTrialState? interrupted = store.Read().ActiveTrial;
    if (interrupted is not null) {
      string attempt = interrupted.AttemptId;
      BuildHostState reconciled = store.Update(state => state.ActiveTrial?.AttemptId == attempt && state.ActiveTrial.Phase != BuildHostProtocol.Confirmed
          ? state with { ActiveTrial = state.ActiveTrial with { Phase = BuildHostProtocol.RollingBack } } : state);
      if (reconciled.ActiveTrial?.AttemptId == attempt && reconciled.ActiveTrial.Phase == BuildHostProtocol.Confirmed)
        FinishConfirmed(options.DataRoot, store, reconciled.ActiveTrial);
      else if (reconciled.ActiveTrial?.AttemptId == attempt && reconciled.ActiveTrial.Phase == BuildHostProtocol.RollingBack)
        RollBack(options, store, reconciled.ActiveTrial, RestartReason, null);
    }

    string? launchedAttempt = null;
    while (!stopping.IsCancellationRequested) {
      // Selection is not readiness. Clear the previous launch's signal before resolving the executable.
      BuildHostState state = store.Update(current => current.ActiveTrial is null
          ? current with { CurrentBuildReadyAtUtc = null } : current);
      BuildTrialState? trial = state.ActiveTrial;
      if (trial is not null && trial.Phase != BuildHostProtocol.Pending)
        throw new InvalidOperationException("Unexpected active build trial.");
      if (options.Standalone && launchedAttempt != trial?.AttemptId && trial is not null)
        throw new InvalidOperationException("Trial did not originate from this host.");
      string id = trial?.CandidateBuildId ?? state.CurrentBuildId
          ?? throw new InvalidOperationException("No current build is selected.");
      string? directory = BuildCatalog.ResolveBuildDirectory(options.BuildsRoot, id);
      string? executable = directory is null ? null : BuildCatalog.ResolveServerExecutable(directory);
      if (executable is null) {
        if (trial is null)
          throw new InvalidOperationException($"Build '{id}' is unavailable.");
        RollBack(options, store, trial, $"Candidate build '{id}' is unavailable", null);
        continue;
      }
      if (trial is not null) {
        BuildCookieBackup? capturedCookies = trial.CookieBackup;
        bool capturedByHost = false;
        if (capturedCookies is null) {
          using var lease = AcquireProfileLease(options.DataRoot, options.ProfileLeaseTimeout);
          capturedCookies = BuildHostRestore.CaptureCookies(options.DataRoot, trial);
          capturedByHost = true;
        }
        string attempt = trial.AttemptId;
        state = store.Update(current => current.ActiveTrial?.AttemptId == attempt && current.ActiveTrial.Phase == BuildHostProtocol.Pending
            ? current with { ActiveTrial = current.ActiveTrial with { Phase = BuildHostProtocol.Starting,
                StartedAtUtc = DateTimeOffset.UtcNow, CookieBackup = current.ActiveTrial.CookieBackup ?? capturedCookies } }
            : current);
        trial = state.ActiveTrial?.AttemptId == attempt && state.ActiveTrial.Phase == BuildHostProtocol.Starting
            ? state.ActiveTrial : null;
        if (trial is null) {
          if (capturedByHost)
            BuildHostRestore.TryDeleteCookieBackup(options.DataRoot, attempt, capturedCookies);
          throw new InvalidOperationException("Trial changed before startup.");
        }
      }
      using var child = new Process { StartInfo = StartInfo(options, executable, id, hostId, trial) };
      launchedAttempt = null;
      var log = new BuildLog(64, 8192);
      var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      try {
        if (!child.Start())
          throw new InvalidOperationException("Could not start the server.");
      } catch (Exception failure) when (trial is not null && failure is not OperationCanceledException) {
        RollBack(options, store, trial, $"Candidate failed to start: {failure.Message}", log.Snapshot());
        continue;
      }
      try {
        child.StandardInput.Close();
        bool isTrial = trial is not null;
        Task output = DrainAsync(child.StandardOutput, Console.Out, log, () => {
          if (ready.TrySetResult() && !isTrial)
            RecordReadiness(store, id);
        });
        Task error = DrainAsync(child.StandardError, Console.Error, log);
        Task exited = child.WaitForExitAsync(CancellationToken.None);
        string? rollbackReason = null;
        if (trial is not null) {
          Task started = await Task.WhenAny(ready.Task, exited, Task.Delay(options.StartupTimeout, stopping));
          if (!stopping.IsCancellationRequested && started == ready.Task) {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            string attempt = trial.AttemptId;
            store.Update(current => current.ActiveTrial?.AttemptId == attempt && current.ActiveTrial.Phase == BuildHostProtocol.Starting
                ? current with { ActiveTrial = current.ActiveTrial with { Phase = BuildHostProtocol.AwaitingConfirmation,
                    ReadyAtUtc = now, DeadlineUtc = now + options.TrialTimeout } } : current);
            var elapsed = Stopwatch.StartNew();
            while (!stopping.IsCancellationRequested && !child.HasExited && elapsed.Elapsed < options.TrialTimeout) {
              BuildTrialState? current = store.Read().ActiveTrial;
              if (current is null || current.AttemptId != attempt || current.Phase == BuildHostProtocol.Confirmed ||
                  options.Standalone && current.Phase == BuildHostProtocol.RollingBack)
                break;
              await Task.WhenAny(exited, Task.Delay(TimeSpan.FromMilliseconds(250), stopping));
            }
            BuildTrialState? latest = store.Read().ActiveTrial;
            if (latest?.AttemptId == attempt && latest.Phase == BuildHostProtocol.Confirmed) {
              FinishConfirmed(options.DataRoot, store, latest);
              trial = null;
            } else if (latest is null || latest.AttemptId != attempt) {
              trial = null;
            } else if (!stopping.IsCancellationRequested && !child.HasExited &&
                (!options.Standalone || latest.Phase != BuildHostProtocol.RollingBack) && elapsed.Elapsed >= options.TrialTimeout) {
              rollbackReason = "Confirmation timed out (dead-man's-switch)";
            }
          } else if (!stopping.IsCancellationRequested && started != exited) {
            rollbackReason = "Startup timed out before server became ready";
          }
        }
        if (stopping.IsCancellationRequested) {
          await StopAsync(child);
          await Task.WhenAll(output, error);
          return 0;
        }
        if (rollbackReason is not null && trial is not null) {
          string attempt = trial.AttemptId;
          state = store.Update(current => current.ActiveTrial?.AttemptId == attempt && current.ActiveTrial.Phase != BuildHostProtocol.Confirmed
              ? current with { ActiveTrial = current.ActiveTrial with { Phase = BuildHostProtocol.RollingBack } } : current);
          if (state.ActiveTrial?.AttemptId != attempt || state.ActiveTrial.Phase != BuildHostProtocol.RollingBack) {
            if (state.ActiveTrial?.Phase == BuildHostProtocol.Confirmed)
              FinishConfirmed(options.DataRoot, store, state.ActiveTrial);
            trial = null;
            rollbackReason = null;
          }
        }
        if (rollbackReason is not null)
          await StopAsync(child);
        else {
          Task signal = Task.Delay(Timeout.InfiniteTimeSpan, stopping);
          await Task.WhenAny(exited, signal);
        }
        if (stopping.IsCancellationRequested)
          await StopAsync(child);
        await Task.WhenAll(output, error);
        if (stopping.IsCancellationRequested)
          return 0;
        int code = child.ExitCode;
        if (trial is not null) {
          BuildTrialState? latest = store.Read().ActiveTrial;
          if (latest?.AttemptId == trial.AttemptId && latest.Phase == BuildHostProtocol.Confirmed) {
            FinishConfirmed(options.DataRoot, store, latest);
          } else if (latest?.AttemptId == trial.AttemptId) {
            string attempt = trial.AttemptId;
            state = store.Update(current => current.ActiveTrial?.AttemptId == attempt && current.ActiveTrial.Phase != BuildHostProtocol.Confirmed
                ? current with { ActiveTrial = current.ActiveTrial with { Phase = BuildHostProtocol.RollingBack } } : current);
            if (state.ActiveTrial?.AttemptId == attempt && state.ActiveTrial.Phase == BuildHostProtocol.RollingBack) {
              rollbackReason ??= code == BuildHostProtocol.RollbackRequestedExitCode ? "Rolled back by user" : $"Candidate exited with code {code} during trial";
              RollBack(options, store, state.ActiveTrial, rollbackReason, log.Snapshot());
              continue;
            }
            if (state.ActiveTrial?.AttemptId == attempt && state.ActiveTrial.Phase == BuildHostProtocol.Confirmed)
              FinishConfirmed(options.DataRoot, store, state.ActiveTrial);
          }
        }
        if (code == BuildHostProtocol.SwitchRequestedExitCode) {
          var pending = store.Read().ActiveTrial;
          if (pending?.Phase == BuildHostProtocol.Pending) {
            launchedAttempt = pending.AttemptId;
            continue;
          }
          await Console.Error.WriteLineAsync("Build host: switch requested without a valid pending trial.");
          return 1;
        }
        return code;
      } finally {
        if (!child.HasExited)
          await StopAsync(child);
      }
    }
    return 0;
  }

  private static string? HostBuildId(string root) {
    string? directory = Directory.GetParent(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory))?.FullName;
    if (directory is null || Path.GetDirectoryName(directory) != Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)))
      return null;
    string id = Path.GetFileName(directory);
    return BuildCatalog.ResolveBuildDirectory(root, id) is null ? null : id;
  }

  private static ProcessStartInfo StartInfo(BuildHostOptions options, string executable, string id, string? hostId, BuildTrialState? trial) =>
      StartInfo(options, executable, id, hostId, trial, OperatingSystem.IsWindows());

  internal static ProcessStartInfo StartInfo(BuildHostOptions options, string executable, string id, string? hostId,
      BuildTrialState? trial, bool isWindows) {
    var start = new ProcessStartInfo(executable) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(executable)!,
        RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
    start.ArgumentList.Add("--data-root"); start.ArgumentList.Add(options.DataRoot);
    start.ArgumentList.Add("--port"); start.ArgumentList.Add(options.Port.ToString(System.Globalization.CultureInfo.InvariantCulture));
    if (options.NoTray) start.ArgumentList.Add("--no-tray");
    if (isWindows) {
      start.ArgumentList.Add("--launcher-pipe");
      start.ArgumentList.Add(Urd.Launcher.LauncherPipeName.ForProfile(options.DataRoot));
    }
    if (options.GitBash is not null) { start.ArgumentList.Add("--git-bash"); start.ArgumentList.Add(options.GitBash); }
    StandaloneLaunch.PrepareChild(start, options);
    start.Environment[BuildHostProtocol.State] = options.StatePath;
    start.Environment[BuildHostProtocol.BuildsRoot] = options.BuildsRoot;
    start.Environment[BuildHostProtocol.SourceRoot] = options.SourceRoot;
    start.Environment[BuildHostProtocol.BuildId] = id;
    start.Environment[BuildHostProtocol.AttemptId] = trial?.AttemptId;
    start.Environment[BuildHostProtocol.SupervisorBuildId] = hostId;
    start.Environment[BuildHostProtocol.Pid] = Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture);
    return start;
  }

  private static void RecordReadiness(BuildHostStateStore store, string id) {
    try {
      // The child may already have queued a switch while its ready line was buffered.
      store.Update(state => state.CurrentBuildId == id
          ? state with { CurrentBuildReadyAtUtc = DateTimeOffset.UtcNow } : state);
    } catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) {
      // A missing receipt must not stop draining a live child's output.
      Console.Error.WriteLine("Build host: could not record readiness.");
    }
  }

  private static async Task DrainAsync(StreamReader input, TextWriter output, BuildLog log, Action? onReady = null) {
    while (await input.ReadLineAsync() is { } line) {
      log.Add(line);
      await output.WriteLineAsync(line);
      if (onReady is null) continue;
      try {
        using var json = JsonDocument.Parse(line);
        if (json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("event", out var value)
            && value.ValueKind == JsonValueKind.String && value.GetString() == "urd-ready")
          onReady();
      } catch (JsonException) {
        // Ordinary server output is not necessarily JSON.
      }
    }
  }

  private static void FinishConfirmed(string dataRoot, BuildHostStateStore store, BuildTrialState trial) {
    BuildHostState result = store.Update(state => state.ActiveTrial?.AttemptId == trial.AttemptId && state.ActiveTrial.Phase == BuildHostProtocol.Confirmed
        ? state.Promote(trial) : state);
    if (result.ActiveTrial?.AttemptId != trial.AttemptId)
      BuildHostRestore.TryDeleteBackup(dataRoot, trial);
  }

  private static void RollBack(BuildHostOptions options, BuildHostStateStore store, BuildTrialState trial, string reason, string? tail) {
    using var lease = AcquireProfileLease(options.DataRoot, options.ProfileLeaseTimeout);
    BuildHostRestore.Profile(options.DataRoot, trial);
    BuildHostState result = store.Update(state => state.ActiveTrial?.AttemptId == trial.AttemptId
        ? state with { CurrentBuildId = trial.PreviousBuildId, ActiveTrial = null,
            LastOutcome = new(trial.AttemptId, trial.CandidateBuildId, trial.PreviousBuildId, "rolled-back", reason, DateTimeOffset.UtcNow, tail) } : state);
    if (result.ActiveTrial?.AttemptId != trial.AttemptId)
      BuildHostRestore.TryDeleteBackup(options.DataRoot, trial);
  }

  private static FileStream AcquireProfileLease(string dataRoot, TimeSpan timeout) {
    string path = Path.Combine(dataRoot, "urd.lock");
    var elapsed = Stopwatch.StartNew();
    while (true) {
      try {
        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
      } catch (IOException) when (elapsed.Elapsed < timeout) {
        // An orphaned child may still be draining after detecting its host's exit.
        Thread.Sleep(50);
      }
    }
  }

  private static async Task StopAsync(Process child) {
    if (child.HasExited) return;
    if (!OperatingSystem.IsWindows())
      _ = Kill(child.Id, 15);
    else
      _ = child.CloseMainWindow();
    await Task.WhenAny(child.WaitForExitAsync(), Task.Delay(TimeSpan.FromSeconds(5)));
    try {
      if (!child.HasExited)
        child.Kill(entireProcessTree: true);
    } catch (InvalidOperationException) when (child.HasExited) {
      // The child exited between the check and kill.
    }
    await child.WaitForExitAsync();
  }

  [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
  private static extern int Kill(int pid, int signal);
}
