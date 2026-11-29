using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace Urd.Server;

[SupportedOSPlatform("windows")]
internal sealed class WindowsBrowserLoginStore : IBrowserLoginStore {
  private const int GenericCredential = 1;
  private const int PersistLocalMachine = 2;
  private const int NotFound = 1168;
  private const int MaxPasswordBytes = 2560;
  private readonly string profileHash;

  internal WindowsBrowserLoginStore(string dataRoot) {
    ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
    if (dataRoot.Length > 32767 || !Path.IsPathFullyQualified(dataRoot))
      throw new ArgumentException("Data root must be a bounded, fully qualified path.", nameof(dataRoot));

    string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataRoot)).ToUpperInvariant();
    profileHash = Hash(path);
  }

  public BrowserLogin? Read(string origin) {
    string target = Target(origin);
    if (!CredRead(target, GenericCredential, 0, out IntPtr pointer)) {
      int error = Marshal.GetLastWin32Error();
      if (error == NotFound)
        return null;
      throw Failure("read", error);
    }

    Credential credential = default;
    try {
      credential = Marshal.PtrToStructure<Credential>(pointer);
      if (credential.CredentialBlobSize > MaxPasswordBytes || credential.CredentialBlobSize % 2 != 0 ||
          (credential.CredentialBlobSize > 0 && credential.CredentialBlob == IntPtr.Zero) || credential.UserName is null)
        throw new InvalidDataException("Stored browser login is invalid.");
      string password = credential.CredentialBlobSize == 0 ? "" :
          Marshal.PtrToStringUni(credential.CredentialBlob, (int)credential.CredentialBlobSize / 2);
      return new BrowserLogin(credential.UserName, password);
    } finally {
      if (credential.CredentialBlob != IntPtr.Zero && credential.CredentialBlobSize <= MaxPasswordBytes)
        Marshal.Copy(new byte[credential.CredentialBlobSize], 0, credential.CredentialBlob, (int)credential.CredentialBlobSize);
      CredFree(pointer);
    }
  }

  public void Save(string origin, BrowserLogin login) {
    string target = Target(origin);
    ArgumentNullException.ThrowIfNull(login);
    ArgumentNullException.ThrowIfNull(login.Username);
    ArgumentNullException.ThrowIfNull(login.Password);
    if (login.Username.Length > 512 || login.Username.Contains('\0'))
      throw new ArgumentException("Browser login username is invalid.", nameof(login));
    if (login.Password.Length > MaxPasswordBytes / 2)
      throw new ArgumentException("Browser login password is too long.", nameof(login));

    byte[] password = MemoryMarshal.AsBytes(login.Password.AsSpan()).ToArray();
    IntPtr blob = IntPtr.Zero;
    try {
      if (password.Length > 0) {
        blob = Marshal.AllocHGlobal(password.Length);
        Marshal.Copy(password, 0, blob, password.Length);
      }
      var credential = new Credential {
        Type = GenericCredential,
        TargetName = target,
        CredentialBlobSize = (uint)password.Length,
        CredentialBlob = blob,
        Persist = PersistLocalMachine,
        UserName = login.Username
      };
      if (!CredWrite(ref credential, 0))
        throw Failure("save", Marshal.GetLastWin32Error());
    } finally {
      if (blob != IntPtr.Zero) {
        Marshal.Copy(new byte[password.Length], 0, blob, password.Length);
        Marshal.FreeHGlobal(blob);
      }
      CryptographicOperations.ZeroMemory(password);
    }
  }

  public bool Forget(string origin) {
    if (CredDelete(Target(origin), GenericCredential, 0))
      return true;
    int error = Marshal.GetLastWin32Error();
    if (error == NotFound)
      return false;
    throw Failure("forget", error);
  }

  private string Target(string origin) {
    ArgumentNullException.ThrowIfNull(origin);
    if (origin.Length > 2048 || !Uri.TryCreate(origin, UriKind.Absolute, out Uri? uri) ||
        uri.Scheme != Uri.UriSchemeHttps ||
        uri.Host.Length == 0 || uri.UserInfo.Length != 0 || uri.AbsolutePath != "/" ||
        uri.Query.Length != 0 || uri.Fragment.Length != 0)
      throw new ArgumentException("Browser login origin is invalid.", nameof(origin));
    string canonicalOrigin = uri.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped).ToLowerInvariant();
    return $"Urd.BrowserLogin.v1/{profileHash}/{Hash(canonicalOrigin)}";
  }

  private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

  private static Win32Exception Failure(string operation, int error) =>
      new(error, $"Unable to {operation} browser login (Windows error {error}).");

  [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
  private struct Credential {
    internal uint Flags;
    internal uint Type;
    internal string? TargetName;
    internal string? Comment;
    internal System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
    internal uint CredentialBlobSize;
    internal IntPtr CredentialBlob;
    internal uint Persist;
    internal uint AttributeCount;
    internal IntPtr Attributes;
    internal string? TargetAlias;
    internal string? UserName;
  }

  [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool CredRead(string target, int type, int flags, out IntPtr credential);

  [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool CredWrite(ref Credential credential, int flags);

  [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool CredDelete(string target, int type, int flags);

  [DllImport("advapi32.dll")]
  private static extern void CredFree(IntPtr buffer);
}
