using Urd.Core.MarkdownRendering;

namespace Urd.Core.TranscriptProjection;

// Weighted estimate for repeated typed reference values in one foreground
// append, including synthetic checkpoint probes. This is a work limit, not a
// measured managed-heap ceiling. Markdig candidates may overcount actual links.
internal sealed class TranscriptMarkdownReferenceParseBudget {
  internal const long MaximumWork = 1024 * 1024;
  long work;

  internal MarkdownReferenceWorkScope Enter() => MarkdownReferenceWorkScope.Enter(Charge);

  void Charge(string? url, string? title) {
    ChargeValue(url);
    ChargeValue(title);
  }

  void ChargeValue(string? value) {
    if (value is null) return;
    long chars = value.Length;
    // Account for text and fragmented records, including downstream copies.
    work += chars * 2 + ((chars + MarkdownParser.FragmentChars - 1) / MarkdownParser.FragmentChars + 1) * 256;
    if (work > MaximumWork) throw new TranscriptSettlementRebuildException();
  }
}
