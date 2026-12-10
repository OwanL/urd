using System.Diagnostics;
using System.Text.Json;

namespace Urd.Server;

internal sealed class BuildHostStateStore(string statePath) {
  private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
  private readonly string statePath = Path.GetFullPath(statePath);

  internal BuildHostState Read() {
    using var lease = AcquireLock();
    return ReadLocked();
  }

  internal BuildHostState Update(Func<BuildHostState, BuildHostState> transform) {
    ArgumentNullException.ThrowIfNull(transform);
    using var lease = AcquireLock();
    BuildHostState before = ReadLocked();
    BuildHostState after = transform(before);
    if (after != before)
      SaveLocked(after);
    return after;
  }

  private FileStream AcquireLock() {
    Directory.CreateDirectory(Path.GetDirectoryName(statePath)!);
    var wait = Stopwatch.StartNew();
    while (true) {
      try {
        return new FileStream(statePath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
      } catch (IOException) when (wait.Elapsed < TimeSpan.FromSeconds(5)) {
        Thread.Sleep(25);
      }
    }
  }

  private BuildHostState ReadLocked() {
    try {
      using var stream = File.OpenRead(statePath);
      return JsonSerializer.Deserialize<BuildHostState>(stream, Json) ?? throw new JsonException("Missing host state.");
    } catch (FileNotFoundException) {
      return new();
    }
  }

  private void SaveLocked(BuildHostState state) {
    string temporaryPath = statePath + ".tmp." + Guid.NewGuid().ToString("N");
    try {
      var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
      if (!OperatingSystem.IsWindows())
        options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
      using (var stream = new FileStream(temporaryPath, options)) {
        JsonSerializer.Serialize(stream, state, Json);
        stream.Flush(flushToDisk: true);
      }
      if (!OperatingSystem.IsWindows())
        File.SetUnixFileMode(temporaryPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
      File.Move(temporaryPath, statePath, overwrite: true);
    } finally {
      File.Delete(temporaryPath);
    }
  }
}
