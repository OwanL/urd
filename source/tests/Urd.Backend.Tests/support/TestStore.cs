using Urd.Core.Storage;

namespace Urd.Backend.Tests.Support;

// Reuses the empty current schema when opening storage is not the behavior under test.
internal static class TestStore {
  private static readonly Lazy<byte[]> EmptySchema = new(CreateEmptySchema);

  internal static UrdStore Open(TemporaryDatabase database) {
    Prepare(database);
    return UrdStore.Open(database.Path);
  }

  internal static void Prepare(TemporaryDatabase database) => Prepare(database.Path);

  internal static void Prepare(string path) {
    if (File.Exists(path))
      return;
    byte[] schema = EmptySchema.Value;
    using var copy = File.Open(path, FileMode.CreateNew, FileAccess.Write);
    copy.Write(schema);
  }

  private static byte[] CreateEmptySchema() {
    using var database = new TemporaryDatabase();
    using (var store = UrdStore.Open(database.Path))
      store.BackupTo(database.Path + ".template");
    return File.ReadAllBytes(database.Path + ".template");
  }
}
