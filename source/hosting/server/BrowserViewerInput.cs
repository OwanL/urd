using System.Text.Json;

namespace Urd.Server;

internal sealed record BrowserViewerInput(BrowserViewerInputKind Kind, float X = 0, float Y = 0, float Dx = 0, float Dy = 0,
    int Width = 0, int Height = 0, string Text = "", int RequestId = 0, bool AudioEnabled = false) {
  private const int MaxCoordinate = 8192;
  private const int MaxWheelDelta = 10_000;
  private const int MinViewport = 240;
  internal const int MaxViewport = 3840;

  internal BrowserViewerInput? Coalesce(BrowserViewerInput next) {
    if (Kind != next.Kind)
      return null;
    return Kind switch {
      BrowserViewerInputKind.PointerMove or BrowserViewerInputKind.Resize => next,
      // Wheel and touch scroll samples are relative. Keep the latest pointer position
      // but accumulate travel within the same bounds as a single wheel command.
      BrowserViewerInputKind.Wheel => next with {
        Dx = Math.Clamp(Dx + next.Dx, -MaxWheelDelta, MaxWheelDelta),
        Dy = Math.Clamp(Dy + next.Dy, -MaxWheelDelta, MaxWheelDelta)
      },
      _ => null
    };
  }

  // Null means malformed JSON/envelope; unsupported or incomplete commands are ignored.
  internal static BrowserViewerInput? Parse(ReadOnlyMemory<byte> json) {
    try {
      using JsonDocument document = JsonDocument.Parse(json);
      JsonElement root = document.RootElement;
      if (root.ValueKind != JsonValueKind.Object || ReadString(root, "type") is not { } type)
        return null;
      return type switch {
        "resize" when ReadNumber(root, "width", MinViewport, MaxViewport, out float width)
            && ReadNumber(root, "height", MinViewport, MaxViewport, out float height) =>
            new(BrowserViewerInputKind.Resize, Width: (int)width, Height: (int)height),
        "click" when ReadPoint(root, out float x, out float y) => new(BrowserViewerInputKind.Click, x, y),
        "pointer" => ParsePointer(root),
        "wheel" when ReadPoint(root, out float x, out float y)
            && ReadNumber(root, "dx", -MaxWheelDelta, MaxWheelDelta, out float dx)
            && ReadNumber(root, "dy", -MaxWheelDelta, MaxWheelDelta, out float dy) => new(BrowserViewerInputKind.Wheel, x, y, dx, dy),
        "key" when ReadString(root, "key") is { Length: > 0 } key => new(BrowserViewerInputKind.Key, Text: key),
        "text" when ReadString(root, "text") is { Length: > 0 } text => new(BrowserViewerInputKind.Text, Text: text),
        "history" when ReadString(root, "direction") == "back" => new(BrowserViewerInputKind.Back),
        "history" when ReadString(root, "direction") == "forward" => new(BrowserViewerInputKind.Forward),
        "copy" when ReadRequestId(root, out int copyRequestId) => new(BrowserViewerInputKind.Copy, RequestId: copyRequestId),
        "audio" when ReadRequestId(root, out int audioRequestId) && root.TryGetProperty("enabled", out JsonElement enabled)
            && enabled.ValueKind is JsonValueKind.True or JsonValueKind.False =>
            new(BrowserViewerInputKind.Audio, RequestId: audioRequestId, AudioEnabled: enabled.GetBoolean()),
        _ => new(BrowserViewerInputKind.Unknown)
      };
    } catch (Exception error) when (error is JsonException or InvalidOperationException) {
      return null;
    }
  }

  private static BrowserViewerInput ParsePointer(JsonElement root) {
    BrowserViewerInputKind kind = ReadString(root, "phase") switch {
      "down" => BrowserViewerInputKind.PointerDown,
      "move" => BrowserViewerInputKind.PointerMove,
      "up" => BrowserViewerInputKind.PointerUp,
      "cancel" => BrowserViewerInputKind.PointerCancel,
      _ => BrowserViewerInputKind.Unknown
    };
    if (kind is BrowserViewerInputKind.PointerCancel or BrowserViewerInputKind.Unknown)
      return new(kind);
    return ReadPoint(root, out float x, out float y) ? new(kind, x, y) : new(BrowserViewerInputKind.Unknown);
  }

  private static bool ReadPoint(JsonElement root, out float x, out float y) {
    bool hasX = ReadNumber(root, "x", 0, MaxCoordinate, out x);
    bool hasY = ReadNumber(root, "y", 0, MaxCoordinate, out y);
    return hasX && hasY;
  }

  private static bool ReadRequestId(JsonElement root, out int requestId) {
    requestId = 0;
    return root.TryGetProperty("requestId", out JsonElement id) && id.ValueKind == JsonValueKind.Number
        && id.TryGetInt32(out requestId) && requestId > 0;
  }

  private static string? ReadString(JsonElement root, string name) =>
      root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

  private static bool ReadNumber(JsonElement root, string name, float min, float max, out float result) {
    result = 0;
    if (!root.TryGetProperty(name, out JsonElement value) || value.ValueKind != JsonValueKind.Number
        || !value.TryGetDouble(out double number) || !double.IsFinite(number))
      return false;
    result = (float)Math.Clamp(number, min, max);
    return true;
  }
}

internal enum BrowserViewerInputKind { Unknown, Resize, Click, PointerDown, PointerMove, PointerUp, PointerCancel, Wheel, Key, Text, Back, Forward, Copy, Audio }

internal readonly record struct QueuedBrowserViewerInput(BrowserViewerInput Input, Task DialogOpened);
