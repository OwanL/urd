using Urd.Core.MarkdownRendering;

namespace Urd.Core.TranscriptProjection;

// A message-local, half-open block range whose list descriptor changed.
// Earlier inline output, identities and source spans remain valid.
internal readonly record struct TranscriptMarkdownListLayout(int SourceStart, int FirstOrder, int EndOrder, bool Loose) {
  internal TranscriptMarkdownBlock Apply(TranscriptMarkdownBlock block) {
    if (block.Order < FirstOrder || block.Order >= EndOrder) return block;
    for (var i = 0; i < block.Contexts.Count; i++) {
      var context = block.Contexts[i];
      if (context.Kind != MarkdownElementKind.List || context.SourceStart != SourceStart) continue;
      var flags = Loose ? context.Flags | TranscriptMarkdownContextState.Loose
          : context.Flags & ~TranscriptMarkdownContextState.Loose;
      if (context.Flags == flags) return block;
      var contexts = block.Contexts.ToArray();
      contexts[i] = context with { Flags = flags };
      return block with { Contexts = contexts, ContentStamp = "" };
    }
    return block;
  }
}
