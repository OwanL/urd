using Markdig;
using Markdig.Helpers;
using Markdig.Parsers;
using Markdig.Parsers.Inlines;
using Markdig.Syntax;

namespace Urd.Core.MarkdownRendering;

// Observe a superset of the lookups made by Markdig 1.6's LinkInlineParser.
// In particular, its AST cannot expose a shortcut whose definition was missing.
// Markdig still decides which candidates actually render; this observer never
// changes how the input is consumed or which inline is emitted.
internal sealed class MarkdownReferenceSyntax(IReadOnlyDictionary<string, MarkdownReferenceDefinition>? prior) {
  // Derive both the normalization semantics and equality from the pinned parser.
  internal static StringComparer LabelComparer { get; } =
      (StringComparer)new LinkReferenceDefinitionGroup().Links.Comparer;

  readonly Dictionary<Block, HashSet<string>> roots = new();
  MarkdownReferenceDefinition[]? definitions;
  HashSet<string>? installed;

  internal static MarkdownPipeline BuildPipeline() {
    var builder = new MarkdownPipelineBuilder()
        .UsePipeTables(new Markdig.Extensions.Tables.PipeTableOptions { UseGfmRules = true })
        .UsePreciseSourceLocation();
    builder.InlineParsers.Replace<LinkInlineParser>(new Observer());
    return builder.Build();
  }

  internal MarkdownParserContext CreateContext() {
    var context = new MarkdownParserContext();
    context.Properties.Add(typeof(MarkdownReferenceSyntax), this);
    return context;
  }

  internal MarkdownReferenceInfo Detach(MarkdownDocument document, MarkdownSourceMap map) {
    definitions ??= ReadDefinitions(document);
    return new(definitions.Select(definition => definition with { Source = map.Convert(definition.Source) }).ToArray(),
        roots.Select(root => new MarkdownReferenceRoot(map.Convert(ToRange(root.Key.Span)), root.Value)).ToArray());
  }

  void Initialize(MarkdownDocument document) {
    if (definitions is not null) return;
    // Capture only real definitions. The block pass is finished, so the first
    // local definition of any label is already selected by Markdig.
    definitions = ReadDefinitions(document);
  }

  static MarkdownReferenceDefinition[] ReadDefinitions(MarkdownDocument document) =>
      document.GetLinkReferenceDefinitions(false)?.OfType<LinkReferenceDefinition>()
        .Select(link => new MarkdownReferenceDefinition(link.Label!, link.Url, link.Title, ToRange(link.Span))).ToArray() ?? [];

  static MarkdownSourceRange ToRange(SourceSpan span) => new(span.Start, span.End + 1);

  void Track(InlineProcessor processor, StringSlice slice) {
    var current = slice.CurrentChar;
    if (current == '!') {
      current = slice.NextChar();
      if (current != '[') return;
    }
    string? label;
    if (current == '[') {
      if (!LinkHelper.TryParseLabel(ref slice, out label, out _)) return;
    } else if (current == ']') {
      // The closing delimiter may look up an explicit full label. A shortcut
      // or collapsed label was already seen when its opener was matched.
      if (slice.NextChar() != '[' || !LinkHelper.TryParseLabelTrivia(ref slice, true, out label, out _)) return;
    } else {
      return;
    }
    if (string.IsNullOrEmpty(label)) return;
    Block root = processor.Block!;
    while (root.Parent is { } parent && parent is not MarkdownDocument) root = parent;
    if (!roots.TryGetValue(root, out var labels)) {
      labels = new(LabelComparer);
      roots.Add(root, labels);
    }
    labels.Add(label);
    // Only install queried labels. A long history of committed definitions
    // should not turn every bounded suffix parse into a dictionary copy.
    if (prior is not null && prior.TryGetValue(label, out var definition)
        && (installed ??= new(LabelComparer)).Add(label)) {
      var links = processor.Document.GetLinkReferenceDefinitions(true).Links;
      links[label] = new LinkReferenceDefinition(definition.Label, definition.Url, definition.Title);
    }
    if (MarkdownReferenceWorkScope.IsActive) {
      var group = processor.Document.GetLinkReferenceDefinitions(false);
      if (group is not null && group.Links.TryGetValue(label, out var resolved))
        MarkdownReferenceWorkScope.Observe(resolved.Url, resolved.Title);
    }
  }

  sealed class Observer : LinkInlineParser {
    public override bool Match(InlineProcessor processor, ref StringSlice slice) {
      var syntax = (MarkdownReferenceSyntax)processor.Context!.Properties[typeof(MarkdownReferenceSyntax)];
      syntax.Initialize(processor.Document);
      syntax.Track(processor, slice);
      return base.Match(processor, ref slice);
    }
  }
}

internal sealed record MarkdownReferenceInfo(MarkdownReferenceDefinition[] Definitions, MarkdownReferenceRoot[] Roots);
internal readonly record struct MarkdownReferenceDefinition(string Label, string? Url, string? Title, MarkdownSourceRange Source);
internal readonly record struct MarkdownReferenceRoot(MarkdownSourceRange Source, IReadOnlySet<string> Labels);
