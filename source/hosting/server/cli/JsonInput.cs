using System.Text.Json;

namespace Urd.Server;

internal sealed class JsonInput<T>(string text) {
  internal T Value { get; } = JsonSerializer.Deserialize<T>(text, ProfileOperations.Json) ?? throw new JsonException();
}
