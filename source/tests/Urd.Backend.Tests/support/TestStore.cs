using Urd.Core.Storage;

namespace Urd.Backend.Tests.Support;

// Reuses the empty current schema when opening storage is not the behavior under test.
internal static class TestStore {
  private static readonly Lazy<byte[]> EmptySchema = new(CreateEmptySchema);

  internal static UrdStore Open(TemporaryDatabase database) {
    if (!File.Exists(database.Path)) {
      byte[] schema = EmptySchema.Value;
      using var copy = File.Open(database.Path, FileMode.CreateNew, FileAccess.Write);
      copy.Write(schema);
    }
    return UrdStore.Open(database.Path);
  }

  private static byte[] CreateEmptySchema() {
    using var database = new TemporaryDatabase();
    using (var store = UrdStore.Open(database.Path))
      store.BackupTo(database.Path + ".template");
    return File.ReadAllBytes(database.Path + ".template");
  }
}
