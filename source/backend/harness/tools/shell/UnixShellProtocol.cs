using System.Buffers.Binary;
using System.Text.Json;

namespace Urd.Core.Tools;

internal static class UnixShellProtocol {
  internal const string LinuxArgument = "--linux-shell-supervisor";
  internal const string Ready = "ready";
  internal const string ErrorPrefix = "error ";
  private const int MaximumRequestBytes = 16 * 1024 * 1024;

  internal static byte[] SerializeRequest(UnixShellRequest request) {
    using var frame = new MemoryStream();
    frame.Position = sizeof(int);
    JsonSerializer.Serialize(frame, request, UnixShellJson.Default.UnixShellRequest);
    int length = checked((int)frame.Length - sizeof(int));
    if (length > MaximumRequestBytes)
      throw new ArgumentException("Unix shell launch parameters are too large.");
    BinaryPrimitives.WriteInt32LittleEndian(frame.GetBuffer(), length);
    return frame.ToArray();
  }

  internal static UnixShellRequest ReadRequest(Stream input) {
    Span<byte> header = stackalloc byte[sizeof(int)];
    input.ReadExactly(header);
    int length = BinaryPrimitives.ReadInt32LittleEndian(header);
    if (length is <= 0 or > MaximumRequestBytes)
      throw new IOException("Invalid Unix shell launch request length.");
    byte[] payload = GC.AllocateUninitializedArray<byte>(length);
    input.ReadExactly(payload);
    return JsonSerializer.Deserialize(payload, UnixShellJson.Default.UnixShellRequest)
        ?? throw new IOException("Missing Unix shell launch parameters.");
  }
}

internal sealed record UnixShellRequest(string Executable, string Command, Dictionary<string, string> Environment, string Directory);
