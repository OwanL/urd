namespace Urd.Core.Security;

public interface IProfileSecretProtector {
  bool IsAvailable { get; }
  byte[] Protect(byte[] plaintext, string purpose);
  byte[] Unprotect(byte[] ciphertext, string purpose);
}
