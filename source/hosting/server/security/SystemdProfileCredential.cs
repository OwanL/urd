using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Urd.Core.Security;

namespace Urd.Server;

internal sealed partial class SystemdProfileCredential(bool enrollmentRequested, string? unit, Func<byte[]?> readMaster) {
  internal const string EnrollmentVariable = "URD_SYSTEMD_PROFILE_KEY";
  private const string CredentialName = "urd-profile-key-v1";
  private const int KeySize = 32;
  private static readonly Lazy<string> SetupScript = new(ReadSetupScript);

  internal bool EnrollmentRequested { get; } = enrollmentRequested;

  internal string? SetupCommand => unit is not null && !EnrollmentRequested
      ? $"sudo /usr/bin/env -i /bin/bash --noprofile --norc -s -- {unit} <<'URD_PROFILE_SETUP'\n{SetupScript.Value}\nURD_PROFILE_SETUP\n"
      : null;

  internal static SystemdProfileCredential? Detect() {
    if (!OperatingSystem.IsLinux())
      return null;
    string? enrollmentValue = Environment.GetEnvironmentVariable(EnrollmentVariable);
    string? systemUnit = DetectUnit();
    return ForEnrollmentValue(enrollmentValue, systemUnit, () => ReadMaster(systemUnit));
  }

  internal static SystemdProfileCredential? ForEnrollmentValue(string? enrollmentValue, string? systemUnit, Func<byte[]?> readMaster) {
    bool requested = enrollmentValue == "1";
    bool invalid = enrollmentValue is not null && !requested;
    // An explicitly malformed value must not silently select the native backend or read a service key.
    if (systemUnit is null && !requested && !invalid)
      return null;
    Func<byte[]?> effectiveReadMaster = readMaster;
    if (invalid)
      effectiveReadMaster = () => null;
    return new(requested || invalid, systemUnit, effectiveReadMaster);
  }

  internal byte[] DeriveKey(Guid profileId, string slotId) {
    if (!Guid.TryParseExact(slotId, "N", out Guid saltId) || saltId == Guid.Empty)
      throw new ProfileSecretException(ProfileSecretFailure.InvalidData);
    byte[]? master = readMaster();
    if (master is null)
      throw new ProfileSecretException(ProfileSecretFailure.MissingKey);
    try {
      if (master.Length != KeySize)
        throw new ProfileSecretException(ProfileSecretFailure.MissingKey);
      return DeriveKey(master, profileId, saltId);
    } finally {
      CryptographicOperations.ZeroMemory(master);
    }
  }

  private static byte[] DeriveKey(ReadOnlySpan<byte> master, Guid profileId, Guid saltId) {
    ReadOnlySpan<byte> domain = "urd:profile-key:systemd-credential:v1:"u8;
    Span<byte> info = stackalloc byte[domain.Length + 16];
    Span<byte> salt = stackalloc byte[16];
    domain.CopyTo(info);
    profileId.TryWriteBytes(info[domain.Length..], bigEndian: true, out _);
    saltId.TryWriteBytes(salt, bigEndian: true, out _);
    var key = new byte[KeySize];
    HKDF.DeriveKey(HashAlgorithmName.SHA256, master, key, salt, info);
    return key;
  }

  private static string? DetectUnit() {
    try {
      return Directory.Exists("/run/systemd/system") ? FindSystemUnit(File.ReadLines("/proc/self/cgroup")) : null;
    } catch (Exception error) when (error is IOException or UnauthorizedAccessException) {
      return null;
    }
  }

  internal static string? FindSystemUnit(IEnumerable<string> cgroups) {
    const string prefix = "0::/system.slice/";
    string? membership = cgroups.FirstOrDefault(line => line.StartsWith(prefix, StringComparison.Ordinal));
    string? candidate = membership?[prefix.Length..];
    return candidate is { Length: <= 200 } && UnitName().IsMatch(candidate) ? candidate : null;
  }

  private static byte[]? ReadMaster(string? systemUnit) {
    if (systemUnit is null || !OperatingSystem.IsLinux())
      return null;
    string directory = $"/run/credentials/{systemUnit}";
    if (Environment.GetEnvironmentVariable("CREDENTIALS_DIRECTORY") != directory)
      return null;
    byte[]? master = null;
    try {
      // The system service's mount namespace and administrator are trusted. A
      // caller-provided environment variable or a plain user directory is not enough.
      if (!HasReadOnlyMount(File.ReadLines("/proc/self/mountinfo"), directory) ||
          new DirectoryInfo(directory).LinkTarget is not null)
        return null;
      string path = Path.Combine(directory, CredentialName);
      if (new FileInfo(path).LinkTarget is not null ||
          (File.GetUnixFileMode(path) & (UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute)) != 0)
        return null;
      using var file = File.OpenRead(path);
      if (file.Length != KeySize)
        return null;
      master = new byte[KeySize];
      file.ReadExactly(master);
      byte[] read = master;
      master = null;
      return read;
    } catch (Exception error) when (error is IOException or UnauthorizedAccessException) {
      return null;
    } finally {
      if (master is not null)
        CryptographicOperations.ZeroMemory(master);
    }
  }

  internal static bool HasReadOnlyMount(IEnumerable<string> mounts, string path) {
    bool found = false;
    foreach (string entry in mounts) {
      string[] fields = entry.Split(' ', 7);
      if (fields.Length != 7 || fields[4] != path)
        continue;
      if (found || fields[3] != "/" || !fields[5].Split(',').Contains("ro", StringComparer.Ordinal))
        return false;
      string[] separated = entry.Split(" - ", 2, StringSplitOptions.None);
      string mountType = separated.Length == 2 ? separated[1].Split(' ', 2)[0] : "";
      if (mountType is not ("ramfs" or "tmpfs"))
        return false;
      found = true;
    }
    return found;
  }

  private static string ReadSetupScript() {
    using Stream stream = typeof(SystemdProfileCredential).Assembly.GetManifestResourceStream("Urd.Server.SystemdProfileSetup.sh")
        ?? throw new InvalidOperationException("The systemd profile setup script is missing.");
    using var reader = new StreamReader(stream);
    return reader.ReadToEnd().ReplaceLineEndings("\n").TrimEnd('\n');
  }

  [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9_.-]*\.service\z", RegexOptions.CultureInvariant)]
  private static partial Regex UnitName();
}
