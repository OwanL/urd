using Microsoft.Extensions.AI;
using Urd.Core.Execution;
using Urd.Core.MarkdownRendering;
using Urd.Core.Sessions;
using static Urd.Core.MarkdownRendering.MarkdownImageCapture;

namespace Urd.Core.Storage;

// The importer is the only consumer of destination paths. Reads use committed message references.
internal sealed class MarkdownImageStorage(Database database, string directory, Action<Guid> imageStored) {
  private readonly ToolImageStore files = new(directory);

  internal void SaveImage(ExecutionIdentity execution, Guid responseId, MarkdownImageTarget target,
      string? workingDirectory) {
    var image = ForTranscript(target.Destination, workingDirectory);
    if (image is null)
      return;

    int inserted = database.Write(transaction => {
      long? ordinal = database.Scalar<long?>(transaction, $"""
        SELECT m.ordinal FROM execution_messages m JOIN sessions s ON s.session_id = m.session_id
        WHERE m.session_id = $session AND m.run_id = $run AND m.message_id = $message
            AND m.role = {(int)TranscriptEntryKind.Text} AND m.history_revision = $revision AND s.history_revision = $revision;
        """, ExecutionSql.Parameters(execution, ("$message", responseId)));
      if (ordinal is null)
        return 0;

      ToolImageReference reference;
      try {
        reference = files.Save(image.Value.Image);
      } catch (Exception failure) when (UnavailableFile(failure)) {
        return 0;
      }
      return database.Execute(transaction, """
        INSERT INTO markdown_images (message_ordinal, image_key, file_hash, media_type, byte_length, width, height)
        VALUES ($ordinal, $key, $hash, $media, $length, $width, $height) ON CONFLICT DO NOTHING;
        """, ("$ordinal", ordinal), ("$key", target.Key), ("$hash", reference.Hash),
          ("$media", reference.MediaType), ("$length", reference.ByteLength),
          ("$width", image.Value.Width), ("$height", image.Value.Height));
    });
    if (inserted != 0)
      imageStored(execution.SessionId);
  }

  internal DataContent? Read(Guid sessionId, MessageRef message, string key) {
    ToolImageReference? reference = database.Read(transaction => database.QuerySingleOrDefault(transaction, $"""
      SELECT i.file_hash, i.media_type, i.byte_length
      FROM execution_messages m JOIN sessions s ON s.session_id = m.session_id
      JOIN markdown_images i ON i.message_ordinal = m.ordinal
      WHERE m.session_id = $session AND m.run_id = $run AND m.message_id = $message
          AND m.role = {(int)TranscriptEntryKind.Text} AND m.history_revision = $revision AND s.history_revision = $revision
          AND i.image_key = $key;
      """, row => new ToolImageReference(row.String("file_hash"), row.String("media_type"), row.Int("byte_length")),
          ("$session", sessionId), ("$run", message.ExecutionId), ("$message", message.MessageId),
          ("$revision", message.HistoryRevision), ("$key", key)));
    try {
      return reference is null ? null : files.Read(reference);
    } catch (Exception failure) when (UnavailableFile(failure)) {
      return null;
    }
  }
}
