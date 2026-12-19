using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace Urd.Core.Providers;

// Match the SDK's stable request bytes, but compare the most recent provider output
// structurally: the SDK can reorder properties and use different JSON escapes on replay.
internal sealed class ResponsesContinuation {
  private sealed record Prefix(int Count, byte[] Digest);
  private sealed record Checkpoint(Prefix Input, Prefix Output, string ResponseId);

  private Checkpoint? checkpoint;
  private Prefix? pending;
  internal bool UsedContinuation { get; private set; }

  internal ReadOnlyMemory<byte> CreateFrame(JsonElement request) {
    var previous = checkpoint;
    Reset(); // A prefix can survive only a completed exchange.
    if (request.ValueKind != JsonValueKind.Object)
      throw new ArgumentException("Request must be an object.", nameof(request));

    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    JsonElement input = default;
    foreach (var property in request.EnumerateObject()) {
      if (property.NameEquals("input") && input.ValueKind == JsonValueKind.Undefined) {
        input = property.Value;
        continue;
      }
      if (property.NameEquals("input") || property.NameEquals("type") || property.NameEquals("stream_id") ||
          property.NameEquals("previous_response_id"))
        throw new ArgumentException("Duplicate input or reserved request property.", nameof(request));
      if (HttpOnly(property)) continue;
      Add(hash, 1, JsonMarshal.GetRawUtf8PropertyName(property));
      Add(hash, 2, JsonMarshal.GetRawUtf8Value(property.Value));
    }
    if (input.ValueKind != JsonValueKind.Array)
      throw new ArgumentException("Request must contain one input array.", nameof(request));

    int length = input.GetArrayLength();
    int skip = 0;
    int index = 0;
    foreach (var item in input.EnumerateArray()) {
      if (previous is not null && index == previous.Input.Count && length > index + previous.Output.Count &&
          CryptographicOperations.FixedTimeEquals(previous.Input.Digest, hash.GetCurrentHash()) &&
          CryptographicOperations.FixedTimeEquals(previous.Output.Digest, OutputDigest(input, index, previous.Output.Count)))
        skip = index + previous.Output.Count;
      Add(hash, 3, JsonMarshal.GetRawUtf8Value(item));
      index++;
    }

    var buffer = new ArrayBufferWriter<byte>();
    using var writer = new Utf8JsonWriter(buffer);
    writer.WriteStartObject();
    writer.WriteString("type", "response.create");
    foreach (var property in request.EnumerateObject()) {
      if (HttpOnly(property)) continue;
      writer.WritePropertyName(property.Name);
      if (skip == 0 || !property.NameEquals("input")) {
        writer.WriteRawValue(JsonMarshal.GetRawUtf8Value(property.Value), skipInputValidation: true);
        continue;
      }
      writer.WriteStartArray();
      index = 0;
      foreach (var item in input.EnumerateArray()) {
        if (index++ >= skip)
          writer.WriteRawValue(JsonMarshal.GetRawUtf8Value(item), skipInputValidation: true);
      }
      writer.WriteEndArray();
    }
    if (skip > 0) writer.WriteString("previous_response_id", previous!.ResponseId);
    writer.WriteEndObject();
    writer.Flush();
    pending = new(length, hash.GetHashAndReset());
    UsedContinuation = skip > 0;
    return buffer.WrittenMemory;
  }

  internal void Complete(JsonElement response) {
    var input = pending;
    Reset();
    if (input is null || response.ValueKind != JsonValueKind.Object ||
        !response.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String ||
        id.GetString() is not { Length: > 0 and <= 1024 } responseId ||
        !response.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.String || !status.ValueEquals("completed") ||
        !response.TryGetProperty("output", out var output) || output.ValueKind != JsonValueKind.Array || output.GetArrayLength() == 0)
      return;
    int count = output.GetArrayLength();
    checkpoint = new(input, new(count, OutputDigest(output, 0, count)), responseId);
  }

  internal void Reset() {
    pending = null;
    checkpoint = null;
    UsedContinuation = false;
  }

  private static bool HttpOnly(JsonProperty property) => property.NameEquals("stream") || property.NameEquals("background");

  private static byte[] OutputDigest(JsonElement items, int start, int count) {
    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    var buffer = new ArrayBufferWriter<byte>();
    using var writer = new Utf8JsonWriter(buffer);
    int index = 0;
    foreach (var item in items.EnumerateArray()) {
      if (index++ < start) continue;
      buffer.ResetWrittenCount();
      writer.Reset(buffer);
      WriteCanonical(writer, item);
      writer.Flush();
      Add(hash, 4, buffer.WrittenSpan);
      if (--count == 0) break;
    }
    return hash.GetHashAndReset();
  }

  private static void WriteCanonical(Utf8JsonWriter writer, JsonElement value) {
    switch (value.ValueKind) {
      case JsonValueKind.Object:
        writer.WriteStartObject();
        foreach (var property in value.EnumerateObject().OrderBy(property => property.Name, StringComparer.Ordinal)) {
          writer.WritePropertyName(property.Name);
          WriteCanonical(writer, property.Value);
        }
        writer.WriteEndObject();
        break;
      case JsonValueKind.Array:
        writer.WriteStartArray();
        foreach (var item in value.EnumerateArray())
          WriteCanonical(writer, item);
        writer.WriteEndArray();
        break;
      default:
        value.WriteTo(writer);
        break;
    }
  }

  private static void Add(IncrementalHash hash, byte tag, ReadOnlySpan<byte> bytes) {
    Span<byte> header = stackalloc byte[1 + sizeof(int)];
    header[0] = tag;
    BinaryPrimitives.WriteInt32BigEndian(header[1..], bytes.Length);
    hash.AppendData(header);
    hash.AppendData(bytes);
  }
}
