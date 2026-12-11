using Urd.Backend.Tests.Support;
using Urd.Core.Storage;
using Xunit;

namespace Urd.Backend.Tests.Storage;

public sealed class DatabaseSchemaImageTests {
  [Fact]
  public void Schema40UpgradeRecoversFromFailure() {
    using var database = new TemporaryDatabase();
    Guid session = database.SeedPrimary();
    database.RecreateSchema(40, "ALTER TABLE input_decisions ADD COLUMN image_ids_json TEXT;");
    database.AssertMigrationFails(40, "image_ids_json");
    Assert.Null(database.SchemaObjectType("user_images"));
    database.Execute("ALTER TABLE input_decisions DROP COLUMN image_ids_json;");
    using UrdStore upgraded = database.OpenCurrent();
    Assert.Equal(1L, database.Scalar($"SELECT COUNT(*) FROM sessions WHERE session_id = '{session:D}';"));
    Assert.Equal("table", database.SchemaObjectType("user_images"));
  }

  [Fact]
  public void Schema64ImageDimensionsMigrationRollsBackAndPreservesUnknownImages() {
    using var database = new TemporaryDatabase();
    Guid session = database.SeedPrompt(startRequest: true).SessionId;
    database.RecreateSchema(64, """
      ALTER TABLE markdown_images ADD COLUMN height INTEGER CHECK (height > 0);
      INSERT INTO markdown_images (message_ordinal, image_key, file_hash, media_type, byte_length)
      SELECT ordinal, 'legacy-key', 'legacy-hash', 'image/png', 123 FROM execution_messages LIMIT 1;
      """); // raw-sql: retain height to fail the second migration step
    Assert.Equal(1L, database.Scalar("SELECT COUNT(*) FROM markdown_images;")); // raw-sql: verify the legacy fixture contains an image
    database.AssertMigrationFails(64, "height");
    Assert.Equal(0L, database.Scalar("SELECT COUNT(*) FROM pragma_table_info('markdown_images') WHERE name = 'width';")); // raw-sql: first column addition rolled back
    Assert.Equal("legacy-hash", database.Scalar("SELECT file_hash FROM markdown_images;")); // raw-sql: the image reference survives failure
    database.Execute("ALTER TABLE markdown_images DROP COLUMN height;");

    using UrdStore upgraded = database.OpenCurrent();
    Assert.Equal(1L, database.Scalar("SELECT COUNT(*) FROM markdown_images WHERE image_key = 'legacy-key' AND file_hash = 'legacy-hash' AND byte_length = 123 AND width IS NULL AND height IS NULL;")); // raw-sql: unknown dimensions stay unknown on retry
    Assert.Equal(session, Assert.Single(upgraded.Sessions.ListPrimaryIds(null).SessionIds));
  }

  [Fact]
  public void Schema65MarkdownImageMigrationRollsBackAndPreservesImages() {
    using var database = new TemporaryDatabase();
    Guid session = database.SeedPrompt(startRequest: true).SessionId;
    database.Execute("""
      INSERT INTO markdown_images SELECT ordinal, 'fresh-gif', 'fresh-hash', 'image/gif', 42, NULL, NULL FROM execution_messages LIMIT 1;
      """); // raw-sql: fresh schema must accept a GIF before reconstructing the older schema
    Assert.Equal(1L, database.Scalar("SELECT COUNT(*) FROM markdown_images WHERE image_key = 'fresh-gif';")); // raw-sql: confirm the fresh GIF was inserted
    database.RecreateSchema(65, """
      DROP TABLE markdown_images;
      CREATE TABLE markdown_images (
          message_ordinal INTEGER NOT NULL REFERENCES execution_messages(ordinal) ON DELETE CASCADE,
          image_key TEXT NOT NULL,
          file_hash TEXT NOT NULL,
          media_type TEXT NOT NULL CHECK (media_type IN ('image/png', 'image/jpeg', 'image/webp')),
          byte_length INTEGER NOT NULL CHECK (byte_length > 0),
          width INTEGER CHECK (width > 0),
          height INTEGER CHECK (height > 0),
          PRIMARY KEY (message_ordinal, image_key)
      ) STRICT;
      INSERT INTO markdown_images SELECT ordinal, 'unknown', 'hash-a', 'image/png', 123, NULL, NULL FROM execution_messages LIMIT 1;
      INSERT INTO markdown_images SELECT ordinal, 'known', 'hash-b', 'image/webp', 456, 20, 30 FROM execution_messages LIMIT 1;
      CREATE VIEW markdown_images_file AS SELECT 1;
      """); // raw-sql: reconstruct the old table and obstruct creation of its replacement index
    string original = database.SchemaSql("markdown_images");
    database.AssertMigrationFails(65, "markdown_images_file");
    Assert.Equal(original, database.SchemaSql("markdown_images")); // raw-sql: replacement is rolled back
    Assert.Equal(2L, database.Scalar("SELECT COUNT(*) FROM markdown_images;")); // raw-sql: both source rows survive failure
    Assert.Equal("view", database.SchemaObjectType("markdown_images_file"));
    database.Execute("DROP VIEW markdown_images_file; CREATE INDEX markdown_images_file ON markdown_images(file_hash);");

    using UrdStore upgraded = database.OpenCurrent();
    Assert.Equal(1L, database.Scalar("SELECT COUNT(*) FROM markdown_images WHERE image_key = 'unknown' AND file_hash = 'hash-a' AND media_type = 'image/png' AND byte_length = 123 AND width IS NULL AND height IS NULL;")); // raw-sql: unknown dimensions and metadata survive
    Assert.Equal(1L, database.Scalar("SELECT COUNT(*) FROM markdown_images WHERE image_key = 'known' AND file_hash = 'hash-b' AND media_type = 'image/webp' AND byte_length = 456 AND width = 20 AND height = 30;")); // raw-sql: known dimensions and metadata survive
    Assert.Equal("file_hash", database.Scalar("SELECT name FROM pragma_index_info('markdown_images_file');")); // raw-sql: file hash lookup remains indexed
    database.AssertForeignKeysValid();
    database.Execute("INSERT INTO markdown_images SELECT ordinal, 'gif', 'hash-gif', 'image/gif', 42, NULL, NULL FROM execution_messages LIMIT 1;");
    database.AssertConstraintsReject(
        "INSERT INTO markdown_images SELECT ordinal, 'bad', 'hash-bad', 'image/svg+xml', 42, NULL, NULL FROM execution_messages LIMIT 1;",
        $"INSERT INTO user_images VALUES ('{session:D}', 'gif', 'source', 'file', 'image/gif', 42, 1, 1);");
    database.Execute("PRAGMA foreign_keys = ON; DELETE FROM execution_messages WHERE ordinal IN (SELECT message_ordinal FROM markdown_images);");
    Assert.Equal(0L, database.Scalar("SELECT COUNT(*) FROM markdown_images;")); // raw-sql: message deletion cascades to every image
  }
}
