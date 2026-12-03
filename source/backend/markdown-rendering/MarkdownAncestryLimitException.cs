namespace Urd.Core.MarkdownRendering;

// Distinguish the parser's depth guard from unsupported Markdown node types.
internal sealed class MarkdownAncestryLimitException() : NotSupportedException("Markdown ancestry exceeds 128 levels.");
