using Latchkey;
using Urd.Core.Security;

namespace Urd.Server;

// ProfileSecrets serializes access off the request/startup threads. Do not probe, log,
// or configure a fallback store: the only writes are to unused random slots.
internal sealed class NativeProfileKeyVault : IProfileKeyVault {
  private ILatchkey? client;

  public byte[]? GetBytes(string slotId) {
    try {
      return Client.GetBytes(slotId);
    } catch (Exception) {
      throw new ProfileSecretException(ProfileSecretFailure.Unavailable);
    }
  }

  public void Set(string slotId, ReadOnlySpan<byte> key) {
    try {
      Client.Set(slotId, key);
    } catch (Exception) {
      throw new ProfileSecretException(ProfileSecretFailure.Unavailable);
    }
  }

  private ILatchkey Client => client ??= LatchkeyFactory.Create(new LatchkeyOptions {
    ServiceName = "com.owanl.urd",
    DisplayName = "Urd profile credentials"
  });
}
