namespace Urd.Core.Security;

public sealed class UnavailableProfileSecretProtector : IProfileSecretProtector {
  public static UnavailableProfileSecretProtector Instance { get; } = new();

  private UnavailableProfileSecretProtector() { }

  public bool IsAvailable => false;

  public byte[] Protect(byte[] plaintext, string purpose) => throw new ProfileSecretException(ProfileSecretFailure.Unavailable);

  public byte[] Unprotect(byte[] ciphertext, string purpose) => throw new ProfileSecretException(ProfileSecretFailure.Unavailable);
}
