using System.Security.Cryptography;
using System.Text;

namespace Urd.Core.TranscriptProjection;

// Only the final board feeds this builder. Cache/formatter parts never consume
// layout coverage, and the digest vocabulary is not used as an ownership index.
internal sealed class TranscriptSupportClosure {
  internal const int MaximumBytes = 2 * 1024 * 1024;
  internal const int MaximumUtf16Units = 1_310_720;
  internal const int MaximumDigests = 256;
  private static readonly Encoding strictUtf8 = new UTF8Encoding(false, true);
  private readonly Dictionary<TranscriptSupportKey, int> uses = new();
  private readonly Dictionary<string, byte[]> support = new(StringComparer.Ordinal);
  private readonly HashSet<string> digests = new(StringComparer.Ordinal);
  private int bytes;
  private int units;

  internal IReadOnlyDictionary<string, byte[]>? Finish() {
    if (uses.Count != 0) throw new InvalidOperationException("Cannot expose an incomplete support closure.");
    return support.Count == 0 ? null : support;
  }

  internal void Require(TranscriptMarkdownBlock host) {
    foreach (var value in host.Values) {
      if (value.Key is null) continue;
      var key = TranscriptSupportKey.From(host.Identity, value);
      if (!key.Valid || value.Context <= 0 || value.Text.Length != 0 || value.Part != 0 || value.Continued)
        throw TranscriptSupportException.Unavailable();
      uses[key] = uses.GetValueOrDefault(key) + 1;
      if (digests.Add(key.Digest) && digests.Count > MaximumDigests)
        throw TranscriptSupportException.Budget();
    }
  }

  internal TranscriptSupportKey[] Requirements() => uses.Keys.ToArray();

  internal void Prove(TranscriptSupportKey key, IEnumerable<TranscriptMarkdownValue> parts, CancellationToken cancellation) {
    // Same digest across owners is common (for example, reference links), but
    // every owner must independently prove complete parts before wire deduplication.
    if (!uses.TryGetValue(key, out int count)) return;
    bool seenDigest = support.ContainsKey(key.Digest);
    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    using var output = seenDigest ? null : new MemoryStream();
    int next = 0;
    long valueUnits = 0, valueBytes = 0;
    bool continued = true;
    Span<byte> encoded = stackalloc byte[TranscriptMarkdownFormatter.MaxEncodedBytes];
    foreach (var part in parts) {
      cancellation.ThrowIfCancellationRequested();
      if (!continued || part.Context != 0 || part.Part != next++ || !key.Matches(part)
          || string.IsNullOrEmpty(part.Text))
        throw TranscriptSupportException.Unavailable();
      int length;
      try {
        length = strictUtf8.GetBytes(part.Text, encoded);
      } catch (ArgumentException) {
        throw TranscriptSupportException.Unavailable();
      }
      valueUnits += part.Text.Length;
      valueBytes += length;
      // A validated typed prefix already exceeds materialization bounds; do
      // not walk arbitrarily many later cache pages or retain an oversized value.
      if ((!seenDigest && valueBytes > MaximumBytes - bytes) || valueUnits * count > MaximumUtf16Units - units)
        throw TranscriptSupportException.Budget();
      hash.AppendData(encoded[..length]);
      output?.Write(encoded[..length]);
      continued = part.Continued;
    }
    if (continued || !Convert.ToHexString(hash.GetHashAndReset()).Equals(key.Digest, StringComparison.Ordinal))
      throw TranscriptSupportException.Unavailable();
    if (output is not null) {
      support.Add(key.Digest, output.ToArray());
      bytes += (int)valueBytes;
    }
    units += (int)(valueUnits * count);
    uses.Remove(key);
  }
}
