using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Urd.Core.TranscriptProjection;
using Urd.Server;
using Xunit;

namespace Urd.Backend.Tests.Hosting;

public sealed class TranscriptSupportVaultTests {
  [Fact]
  public async Task BinaryRecordsAreOrdinalAndWritesAreBoundedIndependentlyOfSse() {
    var vault = new TranscriptSupportVault();
    var big = Encoding.UTF8.GetBytes(new string('a', 1024 * 1024));
    var small = "🌱"u8.ToArray();
    var values = new[] { big, small }.ToDictionary(value => Convert.ToHexString(SHA256.HashData(value)));
    var entry = Entry(Guid.NewGuid(), values);
    Assert.True(vault.Add(entry));
    Guid scope = Guid.NewGuid();
    Assert.True(vault.Grant(scope, [Frame(entry)]));
    using var lease = Assert.IsType<TranscriptSupportLease>(Open(vault, entry, scope).Lease);
    using var wire = new BoundedWrites();
    Assert.True(await lease.WriteAsync(wire, CancellationToken.None));
    byte[] bytes = wire.ToArray();
    Assert.Equal(2 * 68 + big.Length + small.Length, lease.Descriptor.ByteLength);
    Assert.Equal(lease.Descriptor.ByteLength, bytes.Length);
    int offset = 0;
    foreach (var (digest, value) in values.OrderBy(pair => pair.Key, StringComparer.Ordinal)) {
      Assert.Equal(digest, Encoding.ASCII.GetString(bytes.AsSpan(offset, 64)));
      Assert.Equal((uint)value.Length, BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(offset + 64, 4)));
      Assert.True(value.AsSpan().SequenceEqual(bytes.AsSpan(offset + 68, value.Length)));
      offset += 68 + value.Length;
    }
    Assert.Equal(offset, bytes.Length);
  }

  [Fact]
  public void RetiredReadStillConsumesByteAndReaderBudgetUntilReleased() {
    var vault = new TranscriptSupportVault(byteLimit: 300, entryLimit: 4, readLimit: 1);
    byte[] body = new byte[120];
    var first = Entry(Guid.NewGuid(), Value(body));
    var other = Entry(Guid.NewGuid(), Value(new byte[16]));
    var next = Entry(Guid.NewGuid(), Value(body));
    Guid scope = Guid.NewGuid();
    Assert.True(vault.Add(first));
    Assert.True(vault.Add(other));
    Assert.True(vault.Grant(scope, [Frame(first), Frame(other)]));
    using (var reader = Assert.IsType<TranscriptSupportLease>(Open(vault, first, scope).Lease)) {
      Assert.Equal(TranscriptSupportFailure.Unavailable, Open(vault, other, scope).Failure);
      vault.RevokeChat(first.Cursor.Session);
      Assert.True(reader.Revoked.IsCancellationRequested);
      Assert.Equal(TranscriptSupportFailure.Missing, Open(vault, first, scope).Failure);
      Assert.Equal(TranscriptSupportFailure.Unavailable, Open(vault, other, scope).Failure);
      Assert.False(vault.Add(next));
      Assert.False(vault.Grant(Guid.NewGuid(), [Frame(first)]));
    }
    Assert.True(vault.Add(next));
    Assert.True(vault.Grant(scope, [Frame(next)]));
    Assert.Equal(TranscriptSupportFailure.Missing, Open(vault, next, Guid.NewGuid()).Failure);
    using var final = Assert.IsType<TranscriptSupportLease>(Open(vault, next, scope).Lease);
    vault.RevokeWatch(scope);
    Assert.True(final.Revoked.IsCancellationRequested);
  }

  [Fact]
  public void IntrinsicWireOversizeIsTypedAndNotRetryable() {
    var source = Value(new byte[TranscriptSupportClosure.MaximumBytes + 1]);
    var result = TranscriptSupportVault.Entry.Prepare(source, new(Guid.NewGuid(), Guid.NewGuid(), 0, 1),
        new(0, 1), [1], out var entry);
    Assert.Equal(new TranscriptProjectionError(TranscriptProjectionErrorReason.SupportBudgetExceeded, false), result);
    Assert.Null(entry);
  }

  private static TranscriptSupportVault.Entry Entry(Guid chat, Dictionary<string, byte[]> values) {
    Assert.Null(TranscriptSupportVault.Entry.Prepare(values, new(chat, Guid.NewGuid(), 0, 1), new(0, 1), [1], out var entry));
    return Assert.IsType<TranscriptSupportVault.Entry>(entry);
  }

  private static Dictionary<string, byte[]> Value(byte[] body) => new() { [Convert.ToHexString(SHA256.HashData(body))] = body };
  private static TranscriptFrame Frame(TranscriptSupportVault.Entry entry) => new("transcriptDelta", [1], true, entry.Descriptor);
  private static TranscriptSupportRead Open(TranscriptSupportVault vault, TranscriptSupportVault.Entry entry, Guid scope) =>
      vault.Open(entry.Descriptor.Id, scope, entry.Cursor.Session, _ => true, _ => null);

  private sealed class BoundedWrites : MemoryStream {
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) {
      Assert.InRange(buffer.Length, 1, 32 * 1024);
      return base.WriteAsync(buffer, cancellationToken);
    }
  }
}
