using System.Security.Cryptography;
using Urd.Core.Security;
using Urd.Core.Storage;
using Urd.Core.Tools;

namespace Urd.Server;

// The run owns this facade and holds the exclusive profile lease until it detaches storage.
// Native calls may outlive shutdown; none runs under either of the locks below.
internal sealed class ProfileSecrets : IProfileSecretProtector, IDisposable {
  private const int KeySize = 32;
  private static readonly ProfileSecretsStatus Initializing = new(ProfileSecretsState.Initializing);
  private static readonly ProfileSecretsStatus Available = new(ProfileSecretsState.Available);
  private static readonly ProfileSecretsStatus SystemdAvailable = new(ProfileSecretsState.Available,
      "Credential storage: systemd service credential.");
  private static readonly ProfileSecretsStatus NativeWithSystemdConfigured = new(ProfileSecretsState.Available,
      "This profile still uses its original system credential store, not the systemd service credential.");
  private static readonly ProfileSecretsStatus Unavailable = new(ProfileSecretsState.Unavailable,
      "The system credential store is unavailable. Unlock it if needed, then retry.");
  private static readonly ProfileSecretsStatus KeyUnavailable = new(ProfileSecretsState.KeyUnavailable,
      "Urd could not read this profile's key. Unlock the system credential store or restore the original key, then retry.");
  private static readonly ProfileSecretsStatus InvalidData = new(ProfileSecretsState.InvalidData,
      "The protected data or key does not match this profile. Urd did not replace it.");
  private static readonly ProfileSecretsStatus SystemdUnavailable = new(ProfileSecretsState.Unavailable,
      "Urd could not read the service credential. Ask the administrator to check the systemd setup, then retry.");
  private static readonly ProfileSecretsStatus SystemdKeyUnavailable = new(ProfileSecretsState.KeyUnavailable,
      "The original profile key is unavailable. Restore the original systemd credential, then retry.");
  private static readonly ProfileSecretsStatus StillWaiting = new(ProfileSecretsState.Unavailable,
      "The system credential store has not responded yet. Unlock it if prompted, then check again.");
  private readonly object stateGate = new();
  private readonly object storeGate = new();
  private readonly TaskCompletionSource available = new(TaskCreationOptions.RunContinuationsAsynchronously);
  private readonly IProfileKeyVault? vault;
  private readonly SystemdProfileCredential? systemd;
  private readonly string? dataRoot;
  private readonly TimeSpan observationLimit;
  private IProfileSecretProtector? protector;
  private ProfileSecretStorage? storage;
  private ProfileSecretsStatus status = Initializing;
  private bool started, attemptPending, stopping;

  internal ProfileSecrets(IProfileKeyVault vault, string dataRoot, TimeSpan? observationLimit = null,
      SystemdProfileCredential? systemd = null) {
    this.vault = vault;
    this.systemd = systemd;
    this.dataRoot = dataRoot;
    this.observationLimit = observationLimit ?? TimeSpan.FromSeconds(5);
  }

  // Existing host fixtures can supply a ready synthetic protector rather than test the native lifecycle.
  internal ProfileSecrets(IProfileSecretProtector testProtector) {
    protector = testProtector;
    status = testProtector.IsAvailable ? Available : Unavailable;
    if (testProtector.IsAvailable)
      available.TrySetResult();
  }

  internal Task WhenAvailable => available.Task;

  internal ProfileSecretsStatus Status {
    get { lock (stateGate) return status; }
  }

  public bool IsAvailable => Volatile.Read(ref protector)?.IsAvailable == true;

  internal void Start(ProfileSecretStorage profileStorage) {
    if (vault is null)
      return;
    lock (stateGate) {
      if (started || stopping)
        return;
      lock (storeGate)
        storage = profileStorage;
      started = true;
      StartAttempt();
    }
  }

  internal ProfileSecretsStatus Retry() {
    lock (stateGate) {
      if (started && !stopping && !attemptPending && status.State != ProfileSecretsState.Available)
        StartAttempt();
      return status;
    }
  }

  internal void StopInitialization() {
    lock (stateGate) {
      Volatile.Write(ref stopping, true);
      available.TrySetCanceled();
    }
  }

  public byte[] Protect(byte[] plaintext, string purpose) {
    try {
      return CurrentProtector.Protect(plaintext, purpose);
    } catch (ObjectDisposedException) {
      throw new ProfileSecretException(ProfileSecretFailure.Unavailable);
    }
  }

  public byte[] Unprotect(byte[] ciphertext, string purpose) {
    try {
      return CurrentProtector.Unprotect(ciphertext, purpose);
    } catch (ObjectDisposedException) {
      throw new ProfileSecretException(ProfileSecretFailure.Unavailable);
    }
  }

  public void Dispose() {
    StopInitialization();
    // Only local database or sidecar work can be in progress here. The native
    // worker must re-enter this gate before touching the profile after it returns.
    lock (storeGate)
      storage = null;
    if (Interlocked.Exchange(ref protector, null) is ProfileSecretProtector owned && vault is not null)
      owned.Dispose();
  }

  private IProfileSecretProtector CurrentProtector => Volatile.Read(ref protector)
      ?? throw new ProfileSecretException(ProfileSecretFailure.Unavailable);

  private void StartAttempt() {
    status = Initializing;
    attemptPending = true;
    _ = ObserveAsync(Task.Run(Initialize));
  }

  private async Task ObserveAsync(Task<Initialization> pending) {
    Initialization outcome;
    try {
      outcome = await pending.WaitAsync(observationLimit);
    } catch (TimeoutException) {
      lock (stateGate) {
        if (!stopping)
          status = StillWaiting;
      }
      // No new attempt while this native call is outstanding, even after the timeout.
      outcome = await pending;
    }
    lock (stateGate) {
      attemptPending = false;
      if (stopping) {
        outcome.Protector?.Dispose();
        return;
      }
      if (outcome.Protector is not null) {
        Volatile.Write(ref protector, outcome.Protector);
        available.TrySetResult();
      }
      status = outcome.Status;
    }
  }

  private Initialization Initialize() {
    ProfileSecretProtector? candidate = null;
    bool bound = false, useSystemd = false;
    try {
      if (!AesGcm.IsSupported)
        return new(Unavailable);
      ProfileKeyBinding? binding = AccessStorage(secrets => secrets.ReadKeyBinding());
      bound = binding is not null;
      ProfileKeyBackend backend = binding?.Backend ?? (systemd?.EnrollmentRequested == true
          ? ProfileKeyBackend.SystemdCredentialV1 : ProfileKeyBackend.Native);
      useSystemd = backend == ProfileKeyBackend.SystemdCredentialV1;
      candidate = binding is null ? CreateKey(backend) : LoadKey(binding);
      if (candidate is null)
        return new(Unavailable with { SetupCommand = systemd?.SetupCommand });
      AccessStorage(secrets => {
        secrets.MigrateProviderCredentials(candidate);
        ThrowIfStopping();
        bool allowLegacy = !secrets.CookiesProtected();
        BrowserSessionSecrets.ProtectCookies(dataRoot!, candidate, allowLegacy);
        if (allowLegacy)
          secrets.MarkCookiesProtected();
        return true;
      });
      ProfileSecretsStatus ready = useSystemd ? SystemdAvailable : Available;
      if (!useSystemd && systemd?.EnrollmentRequested == true)
        ready = NativeWithSystemdConfigured;
      Initialization outcome = new(ready, candidate);
      candidate = null;
      return outcome;
    } catch (ProfileSecretException failure) {
      return new(failure.Failure switch {
        ProfileSecretFailure.MissingKey when useSystemd => bound ? SystemdKeyUnavailable : SystemdUnavailable,
        ProfileSecretFailure.MissingKey => KeyUnavailable,
        ProfileSecretFailure.InvalidData => InvalidData,
        _ => useSystemd ? SystemdUnavailable : Unavailable
      });
    } catch (Exception) {
      // Do not emit vault or storage exception details (including inner exceptions).
      return new(Unavailable);
    } finally {
      candidate?.Dispose();
    }
  }

  private ProfileSecretProtector? CreateKey(ProfileKeyBackend backend) {
    if (AccessStorage(secrets => secrets.HasProtectedSecrets() || BrowserSessionSecrets.HasProtectedCookies(dataRoot!)))
      throw new ProfileSecretException(ProfileSecretFailure.MissingKey);

    ThrowIfStopping();
    Guid profileId = Guid.NewGuid();
    string slotId = Guid.NewGuid().ToString("N");
    byte[] key = backend == ProfileKeyBackend.SystemdCredentialV1
        ? ReadServiceKey(profileId, slotId) : RandomNumberGenerator.GetBytes(KeySize);
    try {
      if (backend == ProfileKeyBackend.Native && !TryStoreNativeKey(slotId, key))
        return null;
      var binding = new ProfileKeyBinding(profileId, slotId, SHA256.HashData(key), backend);
      AccessStorage(secrets => {
        secrets.BindKey(binding);
        return true;
      });
      return new ProfileSecretProtector(profileId, key);
    } finally {
      CryptographicOperations.ZeroMemory(key);
    }
  }

  private bool TryStoreNativeKey(string slotId, byte[] key) {
    // Set is an upsert and a null native lookup can also mean locked. Never reclaim
    // a slot, even after an uncertain or failed Set. A crash here leaves only an orphan.
    byte[]? readback = null;
    try {
      vault!.Set(slotId, key);
      ThrowIfStopping();
      readback = vault.GetBytes(slotId);
      return readback is not null && CryptographicOperations.FixedTimeEquals(key, readback);
    } catch (Exception) {
      return false;
    } finally {
      if (readback is not null)
        CryptographicOperations.ZeroMemory(readback);
    }
  }

  private ProfileSecretProtector LoadKey(ProfileKeyBinding binding) {
    ThrowIfStopping();
    byte[] key = binding.Backend == ProfileKeyBackend.SystemdCredentialV1
        ? ReadServiceKey(binding.ProfileId, binding.SlotId) : ReadNativeKey(binding.SlotId);
    try {
      if (key.Length != KeySize || !CryptographicOperations.FixedTimeEquals(SHA256.HashData(key), binding.Fingerprint))
        throw new ProfileSecretException(ProfileSecretFailure.InvalidData);
      return new ProfileSecretProtector(binding.ProfileId, key);
    } finally {
      CryptographicOperations.ZeroMemory(key);
    }
  }

  private byte[] ReadNativeKey(string slotId) {
    byte[]? key;
    try {
      key = vault!.GetBytes(slotId);
    } catch (Exception) {
      throw new ProfileSecretException(ProfileSecretFailure.MissingKey);
    }
    return key ?? throw new ProfileSecretException(ProfileSecretFailure.MissingKey);
  }

  private byte[] ReadServiceKey(Guid profileId, string slotId) => systemd?.DeriveKey(profileId, slotId)
      ?? throw new ProfileSecretException(ProfileSecretFailure.MissingKey);

  private T AccessStorage<T>(Func<ProfileSecretStorage, T> operation) {
    lock (storeGate) {
      ThrowIfStopping();
      return operation(storage!);
    }
  }

  private void ThrowIfStopping() {
    if (Volatile.Read(ref stopping))
      throw new ProfileSecretException(ProfileSecretFailure.Unavailable);
  }

  private sealed record Initialization(ProfileSecretsStatus Status, ProfileSecretProtector? Protector = null);
}
