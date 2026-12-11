using Urd.Core.Security;
using Xunit;

namespace Urd.Backend.Tests.Security;

public sealed class ProfileSecretProtectorTests {
  private static readonly Guid ProfileId = Guid.Parse("c2539083-735f-4e89-b28f-84f012bc886d");
  private static readonly byte[] Key = Enumerable.Range(0, 32).Select(value => (byte)value).ToArray();
  private const string Purpose = "provider-credential";

  [Theory]
  [InlineData("")]
  [InlineData("secret value with unicode: 🔒")]
  public void ProtectAndUnprotectRoundTrip(string text) {
    using var protector = CreateProtector();
    byte[] plaintext = System.Text.Encoding.UTF8.GetBytes(text);

    byte[] protectedValue = protector.Protect(plaintext, Purpose);

    Assert.NotEqual(plaintext, protectedValue);
    Assert.Equal(plaintext, protector.Unprotect(protectedValue, Purpose));
  }

  [Fact]
  public void ConstructorCopiesAndValidatesKey() {
    byte[] key = (byte[])Key.Clone();
    using var protector = new ProfileSecretProtector(ProfileId, key);
    byte[] ciphertext = protector.Protect([1, 2], Purpose);
    Array.Clear(key);
    Assert.Equal(new byte[] { 1, 2 }, protector.Unprotect(ciphertext, Purpose));
    Assert.Throws<ArgumentException>(() => new ProfileSecretProtector(ProfileId, new byte[31]));
  }

  [Fact]
  public void ProtectUsesFreshNonceForEachValue() {
    using var protector = CreateProtector();
    byte[] plaintext = System.Text.Encoding.UTF8.GetBytes("same secret");

    byte[] first = protector.Protect(plaintext, Purpose);
    byte[] second = protector.Protect(plaintext, Purpose);

    Assert.NotEqual(first, second);
    Assert.Equal(plaintext, protector.Unprotect(first, Purpose));
    Assert.Equal(plaintext, protector.Unprotect(second, Purpose));
  }

  [Fact]
  public void ProtectedValueIsBoundToPurposeProfileAndKey() {
    using var protector = CreateProtector();
    byte[] ciphertext = protector.Protect([1, 2, 3, 4], Purpose);
    using var otherProfile = new ProfileSecretProtector(Guid.NewGuid(), Key);
    using var otherKey = new ProfileSecretProtector(ProfileId, Enumerable.Repeat((byte)255, 32).ToArray());

    AssertInvalidData(() => protector.Unprotect(ciphertext, "different-purpose"));
    AssertInvalidData(() => otherProfile.Unprotect(ciphertext, Purpose));
    AssertInvalidData(() => otherKey.Unprotect(ciphertext, Purpose));
  }

  [Fact]
  public void UnprotectRejectsMalformedUnsupportedAndTamperedValues() {
    using var protector = CreateProtector();
    byte[] valid = protector.Protect([1, 2, 3, 4], Purpose);
    byte[] unsupportedVersion = (byte[])valid.Clone();
    unsupportedVersion[0]++;
    byte[] changedNonce = (byte[])valid.Clone();
    changedNonce[1] ^= 0x40;
    byte[] changedTag = (byte[])valid.Clone();
    changedTag[13] ^= 0x40;
    byte[] changedPayload = (byte[])valid.Clone();
    changedPayload[^1] ^= 0x40;

    AssertInvalidData(() => protector.Unprotect([], Purpose));
    AssertInvalidData(() => protector.Unprotect(valid[..^1], Purpose));
    AssertInvalidData(() => protector.Unprotect(unsupportedVersion, Purpose));
    AssertInvalidData(() => protector.Unprotect(changedNonce, Purpose));
    AssertInvalidData(() => protector.Unprotect(changedTag, Purpose));
    AssertInvalidData(() => protector.Unprotect(changedPayload, Purpose));
  }

  [Fact]
  public void ProtectRejectsOversizedPlaintextAndInvalidPurpose() {
    using var protector = CreateProtector();

    Assert.Throws<ArgumentException>(() => protector.Protect(new byte[ProfileSecretProtector.MaximumPlaintextBytes + 1], Purpose));
    Assert.Throws<ArgumentException>(() => protector.Protect([], ""));
    Assert.Throws<ArgumentException>(() => protector.Protect([], new string('x', 1025)));
    Assert.Throws<ArgumentException>(() => protector.Protect([], "\uD800"));
  }

  [Fact]
  public void UnavailableSingletonReportsUnavailableForBothOperations() {
    var protector = UnavailableProfileSecretProtector.Instance;

    Assert.False(protector.IsAvailable);
    Assert.Same(UnavailableProfileSecretProtector.Instance, protector);
    Assert.Equal(ProfileSecretFailure.Unavailable,
      Assert.Throws<ProfileSecretException>(() => protector.Protect([], Purpose)).Failure);
    Assert.Equal(ProfileSecretFailure.Unavailable,
      Assert.Throws<ProfileSecretException>(() => protector.Unprotect([], Purpose)).Failure);
  }

  [Fact]
  public async Task ConcurrentProtectAndUnprotectRemainIndependent() {
    using var protector = CreateProtector();

    Task[] operations = Enumerable.Range(0, 32).Select(index => Task.Run(() => {
      byte[] plaintext = System.Text.Encoding.UTF8.GetBytes($"secret-{index}");
      byte[] ciphertext = protector.Protect(plaintext, Purpose);
      Assert.Equal(plaintext, protector.Unprotect(ciphertext, Purpose));
    })).ToArray();

    await Task.WhenAll(operations);
  }

  [Fact]
  public async Task DisposeRacingWithOperationsIsSafeAndSubsequentCallsThrow() {
    var protector = CreateProtector();
    byte[] plaintext = [10, 20, 30];
    byte[] ciphertext = protector.Protect(plaintext, Purpose);
    using var ready = new CountdownEvent(8);
    using var start = new ManualResetEventSlim();
    Task[] operations = Enumerable.Range(0, 8).Select(_ => Task.Factory.StartNew(() => {
      ready.Signal();
      start.Wait();
      for (int attempt = 0; attempt < 100; attempt++) {
        try {
          byte[] protectedValue = protector.Protect(plaintext, Purpose);
          Assert.Equal(plaintext, protector.Unprotect(protectedValue, Purpose));
          Assert.Equal(plaintext, protector.Unprotect(ciphertext, Purpose));
        } catch (ObjectDisposedException) {
          return;
        }
      }
    }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();

    bool allReady;
    try {
      allReady = ready.Wait(TimeSpan.FromSeconds(5));
    } finally {
      start.Set();
      protector.Dispose();
      await Task.WhenAll(operations);
    }
    Assert.True(allReady);
    Assert.False(protector.IsAvailable);
    Assert.Throws<ObjectDisposedException>(() => protector.Protect(plaintext, Purpose));
    Assert.Throws<ObjectDisposedException>(() => protector.Unprotect(ciphertext, Purpose));
    protector.Dispose();
  }

  private static ProfileSecretProtector CreateProtector() => new(ProfileId, Key);

  private static void AssertInvalidData(Action action) {
    ProfileSecretException failure = Assert.Throws<ProfileSecretException>(action);
    Assert.Equal(ProfileSecretFailure.InvalidData, failure.Failure);
    Assert.Null(failure.InnerException);
    Assert.Equal("The protected profile secret is invalid.", failure.Message);
  }
}
