using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Urd.Server;

// SQLite's heap limit is process-wide. Never apply a diagnostic query's budget to chat storage.
internal sealed class SqlReader(string root) {
  internal const string Argument = "--sql-reader";
  private int active;

  internal async Task<byte[]> QueryAsync(Socket client, int leaseFd, byte[] request, CancellationToken stopping) {
    if (Interlocked.Exchange(ref active, 1) != 0)
      return SqlQuery.Error("A SQL query is already running for this profile.");
    try {
      var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "Urd.Server")) {
        WorkingDirectory = root, UseShellExecute = false,
        ArgumentList = { Argument, Environment.ProcessId.ToString(CultureInfo.InvariantCulture), leaseFd.ToString(CultureInfo.InvariantCulture) },
        RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
      };
      start.Environment["DOTNET_PROCESSOR_COUNT"] = "1";
      using var budget = CancellationTokenSource.CreateLinkedTokenSource(stopping);
      budget.CancelAfter(TimeSpan.FromMilliseconds(1500));
      stopping.ThrowIfCancellationRequested();
      using Process reader = Process.Start(start)!;
      Task<byte[]> result = ExchangeAsync(reader, request);
      try {
        // One request per socket. EOF or more input means there is no longer a valid caller.
        Task closed = client.ReceiveAsync(new byte[1], SocketFlags.None, budget.Token).AsTask();
        if (await Task.WhenAny(result, closed) == result)
          return await result;
        stopping.ThrowIfCancellationRequested();
        return SqlQuery.Error(budget.IsCancellationRequested ? "SQL reader exceeded the 1.5 second time limit."
            : "SQL request ended before the reader finished.");
      } finally {
        await budget.CancelAsync();
        try {
          if (!reader.HasExited)
            reader.Kill();
        } finally {
          await reader.WaitForExitAsync(CancellationToken.None);
          // Disconnect or timeout can leave a pending pipe read. Observe it before disposing the pipes.
          await ((Task)result).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
      }
    } catch (Win32Exception) {
      return SqlQuery.Error("Could not start the SQL reader for this build.");
    } catch (IOException) {
      return SqlQuery.Error("The SQL reader exited without a complete response.");
    } finally {
      Volatile.Write(ref active, 0);
    }
  }

  private static async Task<byte[]> ExchangeAsync(Process reader, byte[] request) {
    await ProfileDiscovery.WriteAsync(reader.StandardInput.BaseStream, request, CancellationToken.None);
    byte[] reply = await ProfileDiscovery.ReadAsync(reader.StandardOutput.BaseStream, ProfileDiscovery.MaximumResponse, CancellationToken.None);
    await reader.WaitForExitAsync(CancellationToken.None);
    return reader.ExitCode == 0 ? reply : SqlQuery.Error("SQL reader failed before completing the query.");
  }

  internal static async Task<int> RunAsync(int parent, int leaseFd) {
    const int setParentDeathSignal = 1, kill = 9;
    if (prctl(setParentDeathSignal, kill, 0, 0, 0) != 0 || getppid() != parent ||
        !LinuxProfileLease.OwnsProfile(Environment.CurrentDirectory, parent, leaseFd))
      return 1;
    byte[] request = await ProfileDiscovery.ReadAsync(Console.OpenStandardInput(), ProfileDiscovery.MaximumRequest, CancellationToken.None);
    if (JsonSerializer.Deserialize<string[]>(request) is not ["sql", { } target, { } query, { } session, { } table])
      return 1;
    SQLitePCL.Batteries_V2.Init();
    SQLitePCL.raw.sqlite3_hard_heap_limit64(48 * 1024 * 1024);
    byte[] result = SqlQuery.Run(Path.Combine(Environment.CurrentDirectory, "urd.sqlite"), target, query, session, table);
    await ProfileDiscovery.WriteAsync(Console.OpenStandardOutput(), result, CancellationToken.None);
    return 0;
  }

  [DllImport("libc")]
  private static extern int getppid();

  [DllImport("libc")]
  private static extern int prctl(int option, nuint arg2, nuint arg3, nuint arg4, nuint arg5);
}
