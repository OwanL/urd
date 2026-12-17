using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32;
using Urd.Server;
using Xunit;

namespace Urd.Backend.Tests.Hosting;

[SupportedOSPlatform("windows")]
public sealed class WindowsCommandSetupTests {
  [Fact]
  public void InstallCopiesLauncherWritesUtf8TargetAndMigratesOwnedPath() {
    using var fixture = new Fixture();
    string oldDirectory = Path.Combine(fixture.Root, "old", "app", "cli");
    string stableDirectory = Path.Combine(fixture.Root, "local", "Urd", "bin");
    var store = new MemoryStore {
      UserPath = $"{Path.Combine(fixture.Root, "tools")};{oldDirectory}"
    };
    store.Receipts["CommandDirectory"] = oldDirectory;

    fixture.Install(store, stableDirectory, automatic: true);

    Assert.Equal(File.ReadAllBytes(fixture.Launcher), File.ReadAllBytes(Path.Combine(stableDirectory, "urd.exe")));
    Assert.Equal(Encoding.UTF8.GetBytes(fixture.Target + "\n"), File.ReadAllBytes(Path.Combine(stableDirectory, ".urd-target")));
    Assert.Equal(Path.Combine(fixture.Root, "tools") + ";" + stableDirectory, store.UserPath);
    Assert.Equal(stableDirectory, store.Receipts["CommandDirectory"]);
    Assert.True(WindowsCommandSetup.IsRegistered(stableDirectory, store));
  }

  [Fact]
  public void AutomaticActivationRetargetsButManualSetupPreservesAValidTarget() {
    using var fixture = new Fixture();
    string stableDirectory = Path.Combine(fixture.Root, "local", "Urd", "bin");
    var store = new MemoryStore();
    fixture.Install(store, stableDirectory, automatic: true);

    File.WriteAllText(fixture.Launcher, "new launcher bytes");
    string nextTarget = fixture.CreateTarget("next", "next server");
    fixture.Install(store, stableDirectory, nextTarget, automatic: true);
    Assert.Equal(Encoding.UTF8.GetBytes(nextTarget + "\n"), File.ReadAllBytes(Path.Combine(stableDirectory, ".urd-target")));

    Assert.Equal("launcher bytes", File.ReadAllText(Path.Combine(stableDirectory, "urd.exe")));
    File.Delete(nextTarget);
    Assert.True(WindowsCommandSetup.IsRegistered(stableDirectory, store));
    fixture.Install(store, stableDirectory, automatic: true);
    string manualTarget = fixture.CreateTarget("manual", "manual server");
    fixture.Install(store, stableDirectory, manualTarget, automatic: false);
    Assert.Equal(Encoding.UTF8.GetBytes(fixture.Target + "\n"), File.ReadAllBytes(Path.Combine(stableDirectory, ".urd-target")));
  }

  [Fact]
  public void ForeignCommandsAndStableFilesAreLeftUntouched() {
    using var fixture = new Fixture();
    string stableDirectory = Path.Combine(fixture.Root, "local", "Urd", "bin");
    string foreignDirectory = Path.Combine(fixture.Root, "foreign");
    Directory.CreateDirectory(foreignDirectory);
    File.WriteAllText(Path.Combine(foreignDirectory, "urd.exe"), "foreign command");
    var store = new MemoryStore { UserPath = foreignDirectory };

    Assert.Throws<IOException>(() => fixture.Install(store, stableDirectory, automatic: true));
    Assert.Equal(foreignDirectory, store.UserPath);
    Assert.False(File.Exists(Path.Combine(stableDirectory, "urd.exe")));

    store.UserPath = "";
    Directory.CreateDirectory(stableDirectory);
    string foreignShim = Path.Combine(stableDirectory, "urd.exe");
    File.WriteAllText(foreignShim, "foreign shim");
    Assert.Throws<IOException>(() => fixture.Install(store, stableDirectory, automatic: true));
    Assert.Equal("foreign shim", File.ReadAllText(foreignShim));
  }

  [Fact]
  public void RegistrationRetriesAfterTheFinalReceiptWriteFails() {
    using var fixture = new Fixture();
    string stableDirectory = Path.Combine(fixture.Root, "local", "Urd", "bin");
    var store = new MemoryStore { FailNextReceipt = "CommandDirectory" };

    Assert.Throws<IOException>(() => fixture.Install(store, stableDirectory, automatic: true));
    Assert.True(File.Exists(Path.Combine(stableDirectory, "urd.exe")));
    Assert.True(WindowsCommandSetup.IsRegistered(stableDirectory, store));

    fixture.Install(store, stableDirectory, automatic: true);
    Assert.True(WindowsCommandSetup.IsRegistered(stableDirectory, store));
    Assert.Equal(stableDirectory, store.UserPath);
  }

  [Fact]
  public void ExpandStringAliasDoesNotDuplicateAnOwnedRegistrationOrRewriteOtherEntries() {
    using var fixture = new Fixture();
    string? previousLocalAppData = Environment.GetEnvironmentVariable("LOCALAPPDATA");
    Environment.SetEnvironmentVariable("LOCALAPPDATA", fixture.Root);
    try {
      string stableDirectory = Path.Combine(fixture.Root, "Urd", "bin");
      var store = new MemoryStore { UserPath = "before;after" };
      fixture.Install(store, stableDirectory, automatic: true);

      string unrelated = $"  {Path.Combine("%LOCALAPPDATA%", "other")}  ";
      string alias = Path.Combine("%LOCALAPPDATA%", "Urd", "bin");
      store.UserPath = $"{unrelated};{alias};tail";

      fixture.Install(store, stableDirectory, automatic: true);

      Assert.Equal($"{unrelated};{alias};tail", store.UserPath);
      Assert.True(WindowsCommandSetup.IsRegistered(stableDirectory, store));
    } finally {
      Environment.SetEnvironmentVariable("LOCALAPPDATA", previousLocalAppData);
    }
  }

  [Fact]
  public void RemovalDeletesAnExpandStringAliasForTheOwnedDirectoryAndKeepsOtherEntriesExact() {
    using var fixture = new Fixture();
    string? previousLocalAppData = Environment.GetEnvironmentVariable("LOCALAPPDATA");
    Environment.SetEnvironmentVariable("LOCALAPPDATA", fixture.Root);
    try {
      string stableDirectory = Path.Combine(fixture.Root, "Urd", "bin");
      var store = new MemoryStore();
      fixture.Install(store, stableDirectory, automatic: true);

      string unrelated = $"  {Path.Combine("%LOCALAPPDATA%", "other")}  ";
      string alias = Path.Combine("%LOCALAPPDATA%", "Urd", "bin");
      store.UserPath = $"{unrelated};{alias};tail";

      WindowsCommandSetup.Update(store, stableDirectory, fixture.Target, fixture.Launcher, "", remove: true, automatic: false);

      Assert.Equal($"{unrelated};tail", store.UserPath);
      Assert.Equal("removed", store.Receipts["CommandDirectory"]);
      Assert.False(File.Exists(Path.Combine(stableDirectory, ".urd-target")));
    } finally {
      Environment.SetEnvironmentVariable("LOCALAPPDATA", previousLocalAppData);
    }
  }

  [Fact]
  public void ExpandStringAliasIsNotClaimedWithoutAnOwnershipReceipt() {
    using var fixture = new Fixture();
    string? previousLocalAppData = Environment.GetEnvironmentVariable("LOCALAPPDATA");
    Environment.SetEnvironmentVariable("LOCALAPPDATA", fixture.Root);
    try {
      string stableDirectory = Path.Combine(fixture.Root, "Urd", "bin");
      string alias = Path.Combine("%LOCALAPPDATA%", "Urd", "bin");
      var store = new MemoryStore { UserPath = alias };

      Assert.Throws<IOException>(() => fixture.Install(store, stableDirectory, automatic: true));

      Assert.Equal(alias, store.UserPath);
      Assert.False(File.Exists(Path.Combine(stableDirectory, "urd.exe")));
    } finally {
      Environment.SetEnvironmentVariable("LOCALAPPDATA", previousLocalAppData);
    }
  }

  [Fact]
  public void StringPathDoesNotExpandAnAliasWhenCheckingForAnOwnedRegistration() {
    using var fixture = new Fixture();
    string? previousLocalAppData = Environment.GetEnvironmentVariable("LOCALAPPDATA");
    Environment.SetEnvironmentVariable("LOCALAPPDATA", fixture.Root);
    try {
      string stableDirectory = Path.Combine(fixture.Root, "Urd", "bin");
      string alias = Path.Combine("%LOCALAPPDATA%", "Urd", "bin");
      var store = new MemoryStore { UserPath = alias, PathKind = RegistryValueKind.String };

      fixture.Install(store, stableDirectory, automatic: true);

      Assert.Equal($"{alias};{stableDirectory}", store.UserPath);
      Assert.True(WindowsCommandSetup.IsRegistered(stableDirectory, store));
    } finally {
      Environment.SetEnvironmentVariable("LOCALAPPDATA", previousLocalAppData);
    }
  }

  [Theory]
  [InlineData(1)]
  [InlineData(2)]
  public void UnsupportedPathIsNotTreatedAsMissing(int unsupportedRead) {
    using var fixture = new Fixture();
    var store = new MemoryStore { UnsupportedRead = unsupportedRead };
    string directory = Path.Combine(fixture.Root, "local", "Urd", "bin");
    Assert.Throws<IOException>(() => fixture.Install(store, directory, automatic: true));
    Assert.Null(store.UserPath);
  }

  [Fact]
  public void RemovalUnregistersOwnedPathsAndAutomaticSetupHonoursOptOut() {
    using var fixture = new Fixture();
    string stableDirectory = Path.Combine(fixture.Root, "local", "Urd", "bin");
    var store = new MemoryStore();
    fixture.Install(store, stableDirectory, automatic: true);

    WindowsCommandSetup.Update(store, stableDirectory, fixture.Target, fixture.Launcher, "", remove: true, automatic: false);
    Assert.Equal("removed", store.Receipts["CommandDirectory"]);
    Assert.Equal("", store.UserPath);
    Assert.False(File.Exists(Path.Combine(stableDirectory, ".urd-target")));

    fixture.Install(store, stableDirectory, automatic: true);
    Assert.False(File.Exists(Path.Combine(stableDirectory, ".urd-target")));
    // Existing shells retain the old PATH and Windows keeps the executing shim locked.
    Assert.True(File.Exists(Path.Combine(stableDirectory, "urd.exe")));
    WindowsCommandSetup.Update(store, stableDirectory, fixture.Target, fixture.Launcher, stableDirectory, remove: false, automatic: false);
    Assert.True(File.Exists(Path.Combine(stableDirectory, ".urd-target")));
    Assert.Equal(stableDirectory, store.UserPath);
  }

  private sealed class Fixture : IDisposable {
    internal string Root { get; } = Directory.CreateTempSubdirectory("urd-windows-command-").FullName;
    internal string Launcher { get; }
    internal string Target { get; }

    internal Fixture() {
      Directory.CreateDirectory(Path.Combine(Root, "package", "app"));
      Launcher = Path.Combine(Root, "package", "Start.exe");
      File.WriteAllText(Launcher, "launcher bytes");
      Target = CreateTarget("current", "server bytes");
    }

    internal string CreateTarget(string name, string content) {
      string directory = Path.Combine(Root, name, "app");
      Directory.CreateDirectory(directory);
      string target = Path.Combine(directory, "Urd.Server.exe");
      File.WriteAllText(target, content);
      return target;
    }

    internal void Install(MemoryStore store, string directory, bool automatic) =>
        Install(store, directory, Target, automatic);

    internal void Install(MemoryStore store, string directory, string target, bool automatic) =>
        WindowsCommandSetup.Update(store, directory, target, Launcher, "", remove: false, automatic);

    public void Dispose() => Directory.Delete(Root, recursive: true);
  }

  private sealed class MemoryStore : IWindowsCommandSetupStore {
    internal Dictionary<string, string> Receipts { get; } = new(StringComparer.Ordinal);
    internal string? UserPath { get; set; }
    internal string? FailNextReceipt { get; set; }
    internal RegistryValueKind PathKind { get; init; } = RegistryValueKind.ExpandString;

    public string? ReadReceipt(string name) => Receipts.GetValueOrDefault(name);

    public void WriteReceipt(string name, string value) {
      if (FailNextReceipt == name) {
        FailNextReceipt = null;
        throw new IOException("Injected receipt write failure.");
      }
      Receipts[name] = value;
    }

    public void DeleteReceipt(string name) => Receipts.Remove(name);

    internal int UnsupportedRead { get; init; }
    private int reads;
    public (string? Path, RegistryValueKind Kind) ReadUserPath() =>
        (UserPath, ++reads == UnsupportedRead ? RegistryValueKind.Unknown : PathKind);

    public void WriteUserPath(string? expectedPath, string updatedPath, RegistryValueKind kind) {
      if (!string.Equals(UserPath, expectedPath, StringComparison.Ordinal) || kind != PathKind)
        throw new IOException("The fake user PATH changed.");
      UserPath = updatedPath;
    }
  }
}
