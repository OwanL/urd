using System.Runtime.CompilerServices;
using SQLitePCL;

namespace Urd.Backend.Tests.Support;

internal static class TestSqlite {
  // Independent test databases otherwise contend on a process-wide lock for
  // SQLite's allocation statistics. Keep connection locking and WAL settings intact.
  [ModuleInitializer]
  internal static void Initialize() {
    Batteries_V2.Init();
    // A host that has already initialized SQLite keeps its existing configuration.
    _ = raw.sqlite3_config(raw.SQLITE_CONFIG_MEMSTATUS, 0);
  }
}
