using Urd.Core.MarkdownRendering;

namespace Urd.Core.TranscriptProjection;

// The digest alone is not evidence that the value belongs to this typed owner.
internal readonly record struct TranscriptSupportKey(TranscriptMarkdownIdentity Identity, MarkdownValueKind Kind,
    MarkdownSourceRange Source, string Digest) {
  internal static TranscriptSupportKey From(TranscriptMarkdownIdentity identity, TranscriptMarkdownValue value) =>
      new(identity, value.Kind, value.Source, value.Key!);

  internal bool Matches(TranscriptMarkdownValue part) => Kind == part.Kind && Source == part.Source && Digest == part.Key;

  internal bool Valid => Identity.EntryId != Guid.Empty && Identity.MessageId != Guid.Empty && Enum.IsDefined(Kind)
      && Source.Start >= 0 && Source.End >= Source.Start && Digest is { Length: 64 }
      && Digest.All(ch => ch is (>= '0' and <= '9') or (>= 'A' and <= 'F'));
}

// Best-effort local retention is independent of the support materialization budget.
// Omitted parts can be replayed from the authorized extent on a formatter lane.
internal sealed record TranscriptSupportCapture(Action<TranscriptSupportKey, IEnumerable<TranscriptMarkdownValue>>? Observe) {
  internal const int HostBytes = 16 * 1024;
  internal static TranscriptSupportCapture Retain { get; } = new((Action<TranscriptSupportKey, IEnumerable<TranscriptMarkdownValue>>?)null);
}
