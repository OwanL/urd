using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Urd.Server;

// Encode without allocating a whole logical board or an unbounded individual record.
internal static class TranscriptFrameEncoding {
  private const int PayloadLimit = TranscriptFrame.MaxBytes - TranscriptFrame.RequestEnvelopeBytes;
  private static readonly JsonSerializerOptions Json = new(TranscriptFrame.Json) { Converters = { new BoundedString() } };

  internal static TranscriptFrame[] Batch(string name, TranscriptFrameData data) {
    using var buffer = new FrameBuffer();
    if (buffer.TryWrite(data))
      return [Frame()];

    var first = data with { Window = TranscriptFrame.WithoutRecords(data.Window), Drafts = [] };
    var empty = first with {
      Snapshot = null, SnapshotVersion = null, QuestionsVersion = null, Status = null, Metrics = null, Drafts = null,
      PartIndex = TranscriptFrame.MaxParts - 1, PartCount = TranscriptFrame.MaxParts
    };
    var parts = new List<TranscriptFrameData> { first };
    if (data.Window is { } window) {
      Add(window.Blocks, (part, blocks) => part with { Window = part.Window! with { Blocks = blocks } });
      Add(window.Rows, (part, rows) => part with { Window = part.Window! with { Rows = rows } });
    }
    Add(data.Drafts ?? [], (part, drafts) => part with { Drafts = drafts });

    int bytes = 0;
    var frames = new TranscriptFrame[parts.Count];
    for (int index = 0; index < frames.Length; index++) {
      var part = parts[index] with { PartIndex = index, PartCount = parts.Count };
      bytes += buffer.Measure(part) + TranscriptFrame.RequestEnvelopeBytes;
      if (bytes > SessionEventQueue.MaxTranscriptBytes)
        throw TooLarge();
      frames[index] = Frame();
    }
    return frames;

    TranscriptFrame Frame() => new(name, buffer.Written.ToArray());

    void Add<T>(IReadOnlyList<T> records, Func<TranscriptFrameData, IReadOnlyList<T>, TranscriptFrameData> fill) {
      if (records.Count == 0)
        return;
      int overhead = buffer.Measure(fill(empty, []));
      int size = overhead;
      List<T> group = [];
      foreach (T record in records) {
        int recordBytes = buffer.Measure(record);
        if (recordBytes > PayloadLimit - overhead)
          throw TooLarge();
        if (size + recordBytes + (group.Count == 0 ? 0 : 1) > PayloadLimit) {
          AddPart();
          group = [];
          size = overhead;
        }
        size += recordBytes + (group.Count == 0 ? 0 : 1);
        group.Add(record);
      }
      AddPart();

      void AddPart() {
        if (parts.Count == TranscriptFrame.MaxParts)
          throw TooLarge();
        parts.Add(fill(empty, group));
      }
    }
  }

  // Derive optional row versions from the same bounded encoding used for the whole-board stamp.
  internal static string Stamp<T>(IReadOnlyList<T> rows, string[]? versions = null) {
    using var buffer = new FrameBuffer();
    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
    for (int index = 0; index < rows.Count; index++) {
      buffer.Measure(rows[index]);
      if (versions is not null) {
        SHA256.HashData(buffer.Written, digest);
        versions[index] = Convert.ToHexString(digest);
      }
      hash.AppendData(buffer.Written);
      hash.AppendData("\n"u8);
    }
    return Convert.ToHexString(hash.GetHashAndReset());
  }

  private static InvalidDataException TooLarge() => new("Transcript data exceeds the bounded frame or batch limit.");

  private sealed class FrameBuffer : IBufferWriter<byte>, IDisposable {
    // Utf8JsonWriter can request more space than it uses (for escaped Unicode). Cap that
    // scratch as well as the number of bytes it may commit to a physical frame.
    private const int ScratchLimit = 256 * 1024;
    private readonly byte[] scratch = ArrayPool<byte>.Shared.Rent(ScratchLimit);
    private int writtenBytes;

    internal ReadOnlySpan<byte> Written => scratch.AsSpan(0, writtenBytes);

    internal int Measure<T>(T value) => TryWrite(value) ? writtenBytes : throw TooLarge();

    internal bool TryWrite<T>(T value) {
      writtenBytes = 0;
      try {
        using var writer = new Utf8JsonWriter(this);
        JsonSerializer.Serialize(writer, value, Json);
        writer.Flush();
        return true;
      } catch (InvalidDataException) {
        return false;
      }
    }

    public void Advance(int count) {
      if (count > PayloadLimit - writtenBytes)
        throw TooLarge();
      writtenBytes += count;
    }

    public Memory<byte> GetMemory(int sizeHint = 0) => sizeHint > ScratchLimit - writtenBytes
        ? throw TooLarge() : scratch.AsMemory(writtenBytes, ScratchLimit - writtenBytes);

    public Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;
    public void Dispose() => ArrayPool<byte>.Shared.Return(scratch, clearArray: true);
  }

  // Reject an impossible value before Utf8JsonWriter rents its escaping scratch.
  private sealed class BoundedString : JsonConverter<string> {
    public override string Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        throw new NotSupportedException();

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) {
      Check(value);
      writer.WriteStringValue(value);
    }

    public override void WriteAsPropertyName(Utf8JsonWriter writer, string value, JsonSerializerOptions options) {
      Check(value);
      writer.WritePropertyName(value);
    }

    private static void Check(string value) {
      if (value.Length > PayloadLimit)
        throw TooLarge();
    }
  }
}
