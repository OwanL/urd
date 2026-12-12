using Urd.Core.Security;
using Urd.Core.Storage;

namespace Urd.Backend.Tests.Support;

// Synthetic key and profile identity shared by test stores, including reopened stores.
internal static class TestProfileSecrets {
  internal static IProfileSecretProtector Protector { get; } = new ProfileSecretProtector(
    new Guid("c265b871-80c2-4f45-8c88-491a82c8374b"), Enumerable.Range(0, 32).Select(value => (byte)value).ToArray());

  internal static UrdStore Open(string path) {
    TestStore.Prepare(path);
    return UrdStore.Open(path, Protector);
  }
}
