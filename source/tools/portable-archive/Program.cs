using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using LibGit2Sharp;

namespace PortableArchive;

internal static class Program {
  private static readonly string[] runtimeFiles = [
    "extension.js", "local-copy.js", "sidebar.js", "launcher.js", "sidebar-html.js", "tray-handoff.js", "icon.png", "icon.svg"
  ];
  private static readonly string[] manifestFiles = ["package.json"];
  private const string VsixManifest = """
    <?xml version="1.0" encoding="utf-8"?>
    <PackageManifest Version="2.0.0" xmlns="http://schemas.microsoft.com/developer/vsx-schema/2011">
      <Metadata>
        <Identity Language="en-US" Id="urd" Version="0.1.1" Publisher="urd" />
        <DisplayName>Urd</DisplayName>
        <Description xml:space="preserve">Urd</Description>
        <Icon>extension/icon.png</Icon>
      </Metadata>
      <Installation><InstallationTarget Id="Microsoft.VisualStudio.Code" /></Installation>
      <Dependencies />
      <Assets>
        <Asset Type="Microsoft.VisualStudio.Code.Manifest" Path="extension/package.json" Addressable="true" />
        <Asset Type="Microsoft.VisualStudio.Services.Icons.Default" Path="extension/icon.png" Addressable="true" />
      </Assets>
    </PackageManifest>
    """;
  private const string ContentTypes = """
    <?xml version="1.0" encoding="utf-8"?>
    <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
      <Default Extension="vsixmanifest" ContentType="text/xml" />
      <Default Extension="json" ContentType="application/json" />
      <Default Extension="js" ContentType="application/javascript" />
      <Default Extension="png" ContentType="image/png" />
      <Default Extension="svg" ContentType="image/svg+xml" />
    </Types>
    """;

  public static int Main(string[] args) {
    try {
      if (args.Length == 3 && args[0] == "vsix")
        MakeVsix(args[1], args[2]);
      else if (args.Length == 4 && args[0] == "archive")
        MakeArchive(args[1], args[2], args[3]);
      else
        throw new ArgumentException("Usage: vsix <source> <output> | archive <win-x64|linux-x64|osx-arm64> <layout> <output>");
      return 0;
    } catch (Exception ex) {
      Console.Error.WriteLine(ex.Message);
      return 1;
    }
  }

  private static void MakeVsix(string source, string output) {
    var root = new DirectoryInfo(Path.GetFullPath(source));
    RejectLink(root);
    string manifestPath = Path.Combine(root.FullName, "package.json");
    var paths = manifestFiles.Concat(runtimeFiles).Select(name => new FileInfo(Path.Combine(root.FullName, name))).ToArray();
    foreach (var file in paths)
      CheckFile(file);
    using var manifest = JsonDocument.Parse(File.ReadAllBytes(manifestPath));
    var json = manifest.RootElement;
    if (json.GetProperty("publisher").GetString() != "urd" || json.GetProperty("name").GetString() != "urd" || json.GetProperty("version").GetString() != "0.1.1")
      throw new InvalidDataException("Unexpected VS Code extension identity.");
    var declared = json.GetProperty("files").EnumerateArray().Select(item => item.GetString()).ToArray();
    if (declared.Length != runtimeFiles.Length || !declared.Order(StringComparer.Ordinal).SequenceEqual(runtimeFiles.Order(StringComparer.Ordinal)))
      throw new InvalidDataException("Extension files must match the packaging allowlist.");
    AtomicWrite(output, root.FullName, stream => {
      using var zip = new ZipArchive(stream, ZipArchiveMode.Create, true);
      WriteText(zip, "extension.vsixmanifest", VsixManifest);
      WriteText(zip, "[Content_Types].xml", ContentTypes);
      foreach (var file in paths) {
        CheckFile(file);
        using var input = file.OpenRead();
        using var target = zip.CreateEntry("extension/" + file.Name).Open();
        input.CopyTo(target);
      }
    });
  }

  private static void WriteText(ZipArchive zip, string name, string text) {
    using var writer = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
    writer.Write(text);
  }

  private static void MakeArchive(string rid, string layout, string output) {
    if (rid is not ("win-x64" or "linux-x64" or "osx-arm64"))
      throw new ArgumentException("Unsupported target: " + rid);
    var root = new DirectoryInfo(Path.GetFullPath(layout));
    RejectLink(root);
    string suffix = rid == "win-x64" ? ".zip" : ".tar.gz";
    string filename = Path.GetFileName(output);
    if (!filename.EndsWith(suffix, StringComparison.Ordinal) || filename.Length == suffix.Length)
      throw new ArgumentException("Output filename must end in " + suffix);
    string top = filename[..^suffix.Length];
    if (top is "." or ".." || top.Contains('\\') || top.Contains('/'))
      throw new ArgumentException("Invalid archive name.");

    var executable = new HashSet<string>(StringComparer.Ordinal);
    if (rid != "win-x64") {
      var git = new DirectoryInfo(Path.Combine(root.FullName, ".git"));
      RejectLink(git);
      CheckFile(new FileInfo(Path.Combine(git.FullName, "index")));
      using var repository = new Repository(root.FullName);
      foreach (var entry in repository.Index) {
        if (entry.Mode == Mode.ExecutableFile)
          executable.Add(entry.Path);
      }
      executable.Add("app/Urd.Server");
      if (rid == "linux-x64")
        executable.Add("app/Urd.ShellSupervisor");
      executable.Add("app/agent-bin/urd");
      executable.Add("app/createdump");
      executable.Add($"app/fd/{rid}/fd");
      executable.Add($"app/.playwright/node/{(rid == "osx-arm64" ? "darwin-arm64" : rid)}/node");
    }
    AtomicWrite(output, root.FullName, stream => {
      if (rid == "win-x64") {
        using var zip = new ZipArchive(stream, ZipArchiveMode.Create, true);
        AddZip(zip, root, "");
      } else {
        using var gzip = new GZipStream(stream, CompressionLevel.Optimal, true);
        using var tar = new TarWriter(gzip, TarEntryFormat.Pax, true);
        AddTar(tar, root, "", top, executable);
      }
    });
  }

  private static void AddZip(ZipArchive zip, DirectoryInfo directory, string relative) {
    RejectLink(directory);
    foreach (var item in directory.EnumerateFileSystemInfos().OrderBy(item => item.Name, StringComparer.Ordinal)) {
      RejectLink(item);
      string name = relative + item.Name;
      if (item is DirectoryInfo child) {
        zip.CreateEntry(name + "/");
        AddZip(zip, child, name + "/");
      } else if (item is FileInfo file) {
        CheckFile(file);
        using var input = file.OpenRead();
        using var target = zip.CreateEntry(name).Open();
        input.CopyTo(target);
      } else {
        throw new InvalidDataException("Expected ordinary file: " + item.FullName);
      }
    }
  }

  private static void AddTar(TarWriter tar, DirectoryInfo directory, string relative, string top, HashSet<string> executable) {
    RejectLink(directory);
    tar.WriteEntry(new PaxTarEntry(TarEntryType.Directory, top + (relative.Length == 0 ? "" : "/" + relative.TrimEnd('/'))) { Mode = (UnixFileMode)493 });
    foreach (var item in directory.EnumerateFileSystemInfos().OrderBy(item => item.Name, StringComparer.Ordinal)) {
      RejectLink(item);
      string name = relative + item.Name;
      if (item is DirectoryInfo child)
        AddTar(tar, child, name + "/", top, executable);
      else if (item is FileInfo file) {
        CheckFile(file);
        using var input = file.OpenRead();
        tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, top + "/" + name) {
          Mode = (UnixFileMode)(executable.Contains(name) ? 493 : 420), DataStream = input
        });
      } else {
        throw new InvalidDataException("Expected ordinary file: " + item.FullName);
      }
    }
  }

  private static void RejectLink(FileSystemInfo item) {
    if (!item.Exists || (item.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 || item.LinkTarget != null)
      throw new InvalidDataException("Expected ordinary file or directory, not a link or device: " + item.FullName);
  }

  private static void CheckFile(FileInfo file) {
    file.Refresh();
    RejectLink(file);
    if ((file.Attributes & FileAttributes.Directory) != 0)
      throw new InvalidDataException("Expected a regular file: " + file.FullName);
  }

  private static void AtomicWrite(string output, string inputRoot, Action<Stream> write) {
    output = Path.GetFullPath(output);
    string relative = Path.GetRelativePath(inputRoot, output);
    if (relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) && !Path.IsPathRooted(relative))
      throw new ArgumentException("Output must be outside the input directory.");
    string parent = Path.GetDirectoryName(output)!;
    Directory.CreateDirectory(parent);
    string temp = Path.Combine(parent, ".urd-archive-" + Guid.NewGuid().ToString("N") + ".tmp");
    try {
      using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        write(stream);
      File.Move(temp, output, true);
    } finally {
      if (File.Exists(temp))
        File.Delete(temp);
    }
  }
}
