namespace Urd.Server;

// Native vault calls may block. Callers own the returned bytes and must wipe them.
internal interface IProfileKeyVault {
  byte[]? GetBytes(string slotId);
  void Set(string slotId, ReadOnlySpan<byte> key);
}
