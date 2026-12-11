using System.Security.Cryptography;
using System.Text;

namespace Urd.Core.Security;

public sealed class ProfileSecretProtector : IProfileSecretProtector, IDisposable {
  private const byte Version = 1;
  private const int NonceSize = 12;
  private const int TagSize = 16;
  private const int HeaderSize = 1 + NonceSize + TagSize;
  internal const int MaximumPlaintextBytes = 16 * 1024 * 1024;
  internal const int MaximumCiphertextBytes = HeaderSize + MaximumPlaintextBytes;
  private const int MaxPurposeBytes = 1024;
  private static readonly UTF8Encoding PurposeEncoding = new(false, true);
  private readonly object gate = new();
  private readonly byte[] key;
  private readonly byte[] profileId;
  private bool disposed;

  public ProfileSecretProtector(Guid profileId, byte[] key) {
    ArgumentNullException.ThrowIfNull(key);
    if (key.Length != 32)
      throw new ArgumentException("The profile secret key must be 32 bytes.", nameof(key));
    this.profileId = profileId.ToByteArray();
    this.key = (byte[])key.Clone();
  }

  public bool IsAvailable {
    get { lock (gate) return !disposed && AesGcm.IsSupported; }
  }

  public byte[] Protect(byte[] plaintext, string purpose) {
    lock (gate) {
      ObjectDisposedException.ThrowIf(disposed, this);
      ArgumentNullException.ThrowIfNull(plaintext);
      if (plaintext.Length > MaximumPlaintextBytes)
        throw new ArgumentException("The profile secret is too large.", nameof(plaintext));
      if (!AesGcm.IsSupported)
        throw new ProfileSecretException(ProfileSecretFailure.Unavailable);
      byte[] associatedData = AssociatedData(purpose);
      byte[] envelope = new byte[HeaderSize + plaintext.Length];
      envelope[0] = Version;
      try {
        RandomNumberGenerator.Fill(envelope.AsSpan(1, NonceSize));
        using var aes = new AesGcm(key, TagSize);
        aes.Encrypt(envelope.AsSpan(1, NonceSize), plaintext, envelope.AsSpan(HeaderSize),
          envelope.AsSpan(1 + NonceSize, TagSize), associatedData);
        return envelope;
      } catch (CryptographicException) {
        CryptographicOperations.ZeroMemory(envelope);
        throw new ProfileSecretException(ProfileSecretFailure.Unavailable);
      } catch (PlatformNotSupportedException) {
        CryptographicOperations.ZeroMemory(envelope);
        throw new ProfileSecretException(ProfileSecretFailure.Unavailable);
      } finally {
        CryptographicOperations.ZeroMemory(associatedData);
      }
    }
  }

  public byte[] Unprotect(byte[] ciphertext, string purpose) {
    lock (gate) {
      ObjectDisposedException.ThrowIf(disposed, this);
      ArgumentNullException.ThrowIfNull(ciphertext);
      if (ciphertext.Length < HeaderSize || ciphertext.Length > MaximumCiphertextBytes || ciphertext[0] != Version)
        throw new ProfileSecretException(ProfileSecretFailure.InvalidData);
      if (!AesGcm.IsSupported)
        throw new ProfileSecretException(ProfileSecretFailure.Unavailable);
      byte[] associatedData = AssociatedData(purpose);
      byte[] plaintext = new byte[ciphertext.Length - HeaderSize];
      try {
        using var aes = new AesGcm(key, TagSize);
        aes.Decrypt(ciphertext.AsSpan(1, NonceSize), ciphertext.AsSpan(HeaderSize),
          ciphertext.AsSpan(1 + NonceSize, TagSize), plaintext, associatedData);
        return plaintext;
      } catch (CryptographicException) {
        CryptographicOperations.ZeroMemory(plaintext);
        throw new ProfileSecretException(ProfileSecretFailure.InvalidData);
      } catch (PlatformNotSupportedException) {
        CryptographicOperations.ZeroMemory(plaintext);
        throw new ProfileSecretException(ProfileSecretFailure.Unavailable);
      } finally {
        CryptographicOperations.ZeroMemory(associatedData);
      }
    }
  }

  public void Dispose() {
    lock (gate) {
      if (disposed)
        return;
      disposed = true;
      CryptographicOperations.ZeroMemory(key);
    }
  }

  private byte[] AssociatedData(string purpose) {
    ArgumentNullException.ThrowIfNull(purpose);
    int length;
    try {
      length = PurposeEncoding.GetByteCount(purpose);
    } catch (EncoderFallbackException) {
      throw new ArgumentException("The purpose must be valid UTF-8 text.", nameof(purpose));
    }
    if (length == 0 || length > MaxPurposeBytes)
      throw new ArgumentException("The purpose must be between 1 and 1024 UTF-8 bytes.", nameof(purpose));
    byte[] data = new byte[1 + profileId.Length + length];
    data[0] = Version;
    profileId.CopyTo(data, 1);
    PurposeEncoding.GetBytes(purpose, data.AsSpan(1 + profileId.Length));
    return data;
  }
}
