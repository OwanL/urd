using System.Text.Json;
using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Helpers;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Urd.Core.MarkdownRendering;

// Whole-source, synchronous and deliberately unactivated. Call only outside
// session/database gates. The returned render index owns no parser nodes or source slices.
internal sealed class MarkdownParser {
  internal const int FragmentChars = 128;
  const int MaximumDepth = 128;
  const int MaximumLinkBytes = 2048;
  const int MaximumOtherAttributeBytes = 768;
  // Markdig pipelines own parser instances. Isolate them per calling thread so
  // concurrent scheduler lanes never share mutable extension/parser state.
  [ThreadStatic] static MarkdownPipeline? pipeline;
  [ThreadStatic] static MarkdownPipeline? referencePipeline;
  readonly string source;
  readonly string parserSource;
  readonly bool localImages;
  readonly bool projection;
  readonly bool boundedAttributes;
  readonly CancellationToken cancellation;
  readonly MarkdownSourceMap sourceMap;
  readonly List<MarkdownContextDraft> contexts = [];
  readonly List<MarkdownTextPiece> pieces = [];
  readonly List<MarkdownValueFragment> values = [];
  readonly List<MarkdownRebuildValue>? rebuildValues;

  MarkdownParser(string source, string parserSource, bool localImages, bool projection, bool rebuild,
      bool boundedAttributes, CancellationToken cancellation) {
    this.boundedAttributes = boundedAttributes;
    this.source = source;
    this.parserSource = parserSource;
    this.localImages = localImages;
    this.projection = projection;
    this.cancellation = cancellation;
    sourceMap = new(source);
    if (rebuild) rebuildValues = [];
  }

  internal static MarkdownRenderIndex Parse(string source, bool localImages = true) =>
    Extract(source, ParseDocument(source), localImages);

  internal static MarkdownRenderData ParseProjection(string source, bool localImages, CancellationToken cancellation = default) =>
      ParseProjection(source, localImages, MarkdownReferenceScope.Current, cancellation);

  internal static MarkdownRenderData ParseProjection(string source, bool localImages,
      IReadOnlyDictionary<string, MarkdownReferenceDefinition>? priorDefinitions, CancellationToken cancellation) {
    ArgumentNullException.ThrowIfNull(source);
    cancellation.ThrowIfCancellationRequested();
    // Match Markdig's same-length NUL fixup ourselves. Otherwise a NUL in a
    // later block strips exact source mapping from every earlier code/HTML line.
    var parserSource = source.Replace('\0', '\uFFFD');
    if (!source.Contains('['))
      return ExtractData(source, parserSource, ParseDocument(parserSource), localImages, projection: true, cancellation: cancellation);
    var references = new MarkdownReferenceSyntax(priorDefinitions);
    referencePipeline ??= MarkdownReferenceSyntax.BuildPipeline();
    var document = Markdown.Parse(parserSource, referencePipeline, references.CreateContext());
    return ExtractData(source, parserSource, document, localImages, projection: true, references, cancellation: cancellation);
  }

  // The oracle already knows all definitions. It needs neither a dependency
  // index nor one detached copy of a long resolved value for every use.
  internal static MarkdownRenderData ParseRebuild(string source, bool localImages, CancellationToken cancellation,
      bool boundedAttributes = false) {
    cancellation.ThrowIfCancellationRequested();
    var parserSource = source.Replace('\0', '\uFFFD');
    return ExtractData(source, parserSource, ParseDocument(parserSource), localImages, projection: true,
        rebuild: true, cancellation: cancellation, boundedAttributes: boundedAttributes);
  }

  internal static IEnumerable<MarkdownImageTarget> ReadImageTargets(string source) =>
    ParseDocument(source).Descendants<LinkInline>().Select(ImageTarget).OfType<MarkdownImageTarget>();

  static MarkdownDocument ParseDocument(string source) {
    ArgumentNullException.ThrowIfNull(source);
    pipeline ??= new MarkdownPipelineBuilder()
      .UsePipeTables(new PipeTableOptions { UseGfmRules = true })
      .UsePreciseSourceLocation().Build();
    return Markdown.Parse(source, pipeline);
  }

  // An image in another image's label contributes only alternative text.
  static MarkdownImageTarget? ImageTarget(LinkInline link) {
    if (!link.IsImage)
      return null;
    for (ContainerInline? parent = link.Parent; parent is not null; parent = parent.Parent)
      if (parent is LinkInline { IsImage: true }) return null;
    return MarkdownImageTarget.FromDestination(link.Url);
  }

  // Internal extraction boundary also permits checking unknown-node rejection.
  // Supplied parser locations must refer to this exact, unnormalized source.
  internal static MarkdownRenderIndex Extract(string source, MarkdownDocument document, bool localImages = true) {
    var data = ExtractData(source, source, document, localImages, projection: false);
    return new(data.SourceUtf8Bytes, data.Pieces, data.Contexts, data.Values);
  }

  static MarkdownRenderData ExtractData(string source, string parserSource, MarkdownDocument document, bool localImages,
      bool projection, MarkdownReferenceSyntax? references = null, bool rebuild = false, bool boundedAttributes = false,
      CancellationToken cancellation = default) {
    cancellation.ThrowIfCancellationRequested();
    var parser = new MarkdownParser(source, parserSource, localImages, projection, rebuild, boundedAttributes, cancellation);
    var root = parser.AddContext(MarkdownElementKind.Document, -1, new(0, source.Length));
    parser.ParseBlocks(document, root, 0);
    parser.FinishContext(root);
    var data = parser.Finish();
    if (references is null && !(rebuild && source.Contains('['))) return data;
    return data with {
      References = references?.Detach(document, parser.sourceMap),
      ReferencePackingRoots = parser.ReferencePackingRoots(data)
    };
  }

  void ParseBlocks(ContainerBlock blocks, int parent, int depth) {
    CheckDepth(depth);
    foreach (var block in blocks) ParseBlock(block, parent, depth + 1);
  }

  void ParseBlock(Block block, int parent, int depth) {
    CheckDepth(depth);
    var range = Range(block, parent);
    switch (block) {
      case ParagraphBlock paragraph:
        Leaf(paragraph, MarkdownElementKind.Paragraph, parent, depth);
        break;
      case HeadingBlock heading:
        var headingId = AddContext(MarkdownElementKind.Heading, parent, range);
        contexts[headingId] = contexts[headingId] with { Level = heading.Level };
        ParseInlines(heading.Inline, headingId, depth);
        FinishContext(headingId);
        break;
      case CodeBlock code:
        Code(code, parent);
        break;
      case HtmlBlock html when projection:
        var htmlId = AddContext(MarkdownElementKind.Html, parent, range);
        Html(html, htmlId);
        FinishContext(htmlId);
        break;
      case HtmlBlock html:
        Html(html, parent);
        break;
      case QuoteBlock quote:
        Container(quote, MarkdownElementKind.Quote, parent, depth);
        break;
      case ListBlock list:
        var listId = AddContext(MarkdownElementKind.List, parent, range);
        contexts[listId] = contexts[listId] with { Ordered = list.IsOrdered, Loose = list.IsLoose };
        if (list.IsOrdered) AddValueFragments(MarkdownValueKind.OrderedStart, list.OrderedStart ?? "1", listId);
        var itemPosition = 0;
        foreach (var child in list) {
          if (child is not ListItemBlock item) throw Unsupported(child);
          var itemId = AddContext(MarkdownElementKind.Item, listId, Range(item, listId));
          contexts[itemId] = contexts[itemId] with { Position = itemPosition++ };
          ParseBlocks(item, itemId, depth + 1);
          FinishContext(itemId);
        }
        FinishContext(listId);
        break;
      case Table table:
        Table(table, parent, depth);
        break;
      case ThematicBreakBlock:
        var thematic = AddContext(MarkdownElementKind.ThematicBreak, parent, range);
        AddPiece(thematic, MarkdownTextKind.ThematicBreak, "", range, MarkdownSourceMapping.Container, 0, false);
        FinishContext(thematic);
        break;
      case LinkReferenceDefinitionGroup:
        // Definitions are non-rendering syntax. Resolved values are detached on links.
        break;
      default:
        throw Unsupported(block);
    }
  }

  void Leaf(LeafBlock block, MarkdownElementKind kind, int parent, int depth) {
    var id = AddContext(kind, parent, Range(block, parent));
    ParseInlines(block.Inline, id, depth);
    FinishContext(id);
  }

  void Container(ContainerBlock block, MarkdownElementKind kind, int parent, int depth) {
    var id = AddContext(kind, parent, Range(block, parent));
    ParseBlocks(block, id, depth);
    FinishContext(id);
  }

  void Html(HtmlBlock html, int parent) {
    // Parser line slices exclude quote/list markers. A contiguous block source
    // substring would incorrectly render those markers on subsequent lines.
    for (var index = 0; index < html.Lines.Count; index++) {
      cancellation.ThrowIfCancellationRequested();
      var line = html.Lines.Lines[index];
      var slice = line.Slice;
      var original = ReferenceEquals(slice.Text, parserSource);
      var range = original ? new MarkdownSourceRange(slice.Start, slice.End + 1) : Range(html, parent);
      AddTextPieces(slice.ToString(), parent, MarkdownTextKind.Literal, range, original);
      var newline = line.NewLine.AsString();
      if (newline.Length == 0) continue;
      var newlineRange = original ? new MarkdownSourceRange(range.End, range.End + newline.Length) : range;
      if (newlineRange.End > source.Length || !source.AsSpan(newlineRange.Start, newlineRange.End - newlineRange.Start).SequenceEqual(newline))
        newlineRange = Range(html, parent);
      AddTextPieces(newline, parent, MarkdownTextKind.Literal, newlineRange);
    }
  }

  void Code(CodeBlock code, int parent) {
    var id = AddContext(MarkdownElementKind.Code, parent, Range(code, parent));
    if (code is FencedCodeBlock fenced) {
      AddValueFragments(MarkdownValueKind.Language, fenced.Info ?? "", id);
      AddValueFragments(MarkdownValueKind.FenceInfo, fenced.Arguments ?? "", id);
    }
    for (var index = 0; index < code.Lines.Count; index++) {
      cancellation.ThrowIfCancellationRequested();
      var line = code.Lines.Lines[index];
      var slice = line.Slice;
      var original = ReferenceEquals(slice.Text, parserSource);
      var lineRange = original ? new MarkdownSourceRange(slice.Start, slice.End + 1) : contexts[id].Source;
      var lineId = AddContext(MarkdownElementKind.CodeLine, id, lineRange);
      contexts[lineId] = contexts[lineId] with { Position = index };
      AddTextPieces(slice.ToString(), lineId, MarkdownTextKind.Code, lineRange, original);
      var newline = line.NewLine.AsString();
      var newlineRange = original ? new MarkdownSourceRange(slice.End + 1, slice.End + 1 + newline.Length) : lineRange;
      if (newlineRange.End > source.Length || !source.AsSpan(newlineRange.Start, newlineRange.End - newlineRange.Start).SequenceEqual(newline))
        newlineRange = contexts[id].Source;
      // CommonMark code text ends each logical line with LF. CRLF/CR is a
      // transformation; a final missing line ending is generated, not exact text.
      if (newline.Length == 0) {
        var generatedAt = projection ? new MarkdownSourceRange(newlineRange.End, newlineRange.End) : newlineRange;
        AddPiece(lineId, MarkdownTextKind.Code, "\n", generatedAt, MarkdownSourceMapping.Container, 0, false);
      }
      else
        AddTextPieces("\n", lineId, MarkdownTextKind.Code, newlineRange);
      contexts[lineId] = contexts[lineId] with { Source = new(lineRange.Start, Math.Max(lineRange.End, newlineRange.End)) };
      FinishContext(lineId);
    }
    FinishContext(id);
  }

  void Table(Table table, int parent, int depth) {
    var tableId = AddContext(MarkdownElementKind.Table, parent, Range(table, parent));
    var headers = new Dictionary<int, int>();
    for (var rowIndex = 0; rowIndex < table.Count; rowIndex++) {
      cancellation.ThrowIfCancellationRequested();
      if (table[rowIndex] is not TableRow row) throw Unsupported(table[rowIndex]);
      var rowId = AddContext(MarkdownElementKind.Row, tableId, Range(row, tableId));
      contexts[rowId] = contexts[rowId] with { Position = rowIndex, Header = row.IsHeader };
      for (var column = 0; column < row.Count; column++) {
        if (row[column] is not TableCell cell) throw Unsupported(row[column]);
        var cellId = AddContext(MarkdownElementKind.Cell, rowId, Range(cell, rowId));
        if (row.IsHeader) headers[column] = cellId;
        var alignment = column < table.ColumnDefinitions.Count ? table.ColumnDefinitions[column].Alignment : null;
        contexts[cellId] = contexts[cellId] with {
          Position = column,
          Header = row.IsHeader,
          Alignment = alignment switch {
            TableColumnAlign.Left => MarkdownTableAlignment.Left,
            TableColumnAlign.Center => MarkdownTableAlignment.Center,
            TableColumnAlign.Right => MarkdownTableAlignment.Right,
            _ => MarkdownTableAlignment.None
          },
          HeaderCell = headers.GetValueOrDefault(column, -1)
        };
        ParseBlocks(cell, cellId, depth + 1);
        FinishContext(cellId);
      }
      FinishContext(rowId);
    }
    FinishContext(tableId);
  }

  void ParseInlines(ContainerInline? container, int parent, int depth) {
    CheckDepth(depth);
    for (var inline = container?.FirstChild; inline is not null; inline = inline.NextSibling)
      ParseInline(inline, parent, depth + 1);
  }

  void ParseInline(Inline inline, int parent, int depth) {
    CheckDepth(depth);
    var range = Range(inline, parent);
    switch (inline) {
      case LiteralInline literal:
        AddTextPieces(literal.Content.ToString(), parent, MarkdownTextKind.Text, range);
        break;
      case CodeInline code:
        var codeId = AddContext(MarkdownElementKind.InlineCode, parent, range);
        AddTextPieces(code.Content, codeId, MarkdownTextKind.Code, projection ? InlineCodeRange(code, range) : range);
        FinishContext(codeId);
        break;
      case EmphasisInline emphasis when emphasis.DelimiterCount is 1 or 2:
        var emphasisId = AddContext(emphasis.DelimiterCount == 1 ? MarkdownElementKind.Emphasis : MarkdownElementKind.Strong, parent, range);
        ParseInlines(emphasis, emphasisId, depth);
        FinishContext(emphasisId);
        break;
      case LinkInline link when link.IsImage:
        if (localImages && ImageTarget(link) is { } image)
          ParseImage(link, image, parent, range);
        else if (boundedAttributes && link.Url is { Length: > MarkdownImageTarget.MaximumDestinationLength })
          ParseImage(link, null, parent, range);
        else
          AddLiteralSource(parent, range);
        break;
      case LinkInline link:
        ParseLink(link, parent, range, depth);
        break;
      case AutolinkInline auto:
        ParseAutolink(auto, parent, range);
        break;
      case HtmlEntityInline entity:
        AddTextPieces(entity.Transcoded.ToString(), parent, MarkdownTextKind.Text, range);
        break;
      case HtmlInline:
        AddLiteralSource(parent, range);
        break;
      case LineBreakInline lineBreak:
        AddTextPieces("\n", parent, lineBreak.IsHard ? MarkdownTextKind.HardBreak : MarkdownTextKind.SoftBreak, range);
        break;
      // An unresolved link or image opener is text, just like other unmatched delimiters.
      case DelimiterInline delimiter when inline.GetType() == typeof(DelimiterInline)
          || inline.GetType() == typeof(LinkDelimiterInline):
        AddTextPieces(delimiter.ToLiteral(), parent, MarkdownTextKind.Text, range);
        ParseInlines(delimiter, parent, depth);
        break;
      default:
        throw Unsupported(inline);
    }
  }

  MarkdownSourceRange InlineCodeRange(CodeInline code, MarkdownSourceRange containing) {
    var start = containing.Start + code.DelimiterCount;
    var end = containing.End - code.DelimiterCount;
    if (end < start) return containing;
    if (source.AsSpan(start, end - start).SequenceEqual(code.Content)) return new(start, end);
    // CommonMark may trim one space on each side. Only claim an exact map
    // if the complete normalized content really is that original substring.
    if (end - start >= 2 && source[start] == ' ' && source[end - 1] == ' '
        && source.AsSpan(start + 1, end - start - 2).SequenceEqual(code.Content))
      return new(start + 1, end - 1);
    return containing;
  }

  void ParseImage(LinkInline link, MarkdownImageTarget? image, int parent, MarkdownSourceRange range) {
    var id = AddContext(MarkdownElementKind.Image, parent, range);
    if (image is not null) AddValueFragments(MarkdownValueKind.ImageKey, image.Key, id);
    var alt = string.Concat(link.Descendants().Select(node => node switch {
      LiteralInline literal => literal.Content.ToString(),
      HtmlEntityInline entity => entity.Transcoded.ToString(),
      CodeInline code => code.Content,
      LineBreakInline => " ",
      _ => ""
    }));
    if (alt.Length == 0)
      AddPiece(id, MarkdownTextKind.Text, "", range, MarkdownSourceMapping.Containing, 0, false);
    else
      AddTextPieces(alt, id, MarkdownTextKind.Text, range, allowExact: false);
    FinishContext(id);
  }

  void ParseLink(LinkInline link, int parent, MarkdownSourceRange range, int depth) {
    var linkId = AddContext(MarkdownElementKind.Link, parent, range);
    if (link.Url is not null) {
      AddValueFragments(MarkdownValueKind.Destination, link.Url, linkId);
      if (link.Title is not null) AddValueFragments(MarkdownValueKind.Title, link.Title, linkId);
    }
    ParseInlines(link, linkId, depth);
    FinishContext(linkId);
  }

  void ParseAutolink(AutolinkInline auto, int parent, MarkdownSourceRange range) {
    var autoId = AddContext(MarkdownElementKind.Link, parent, range);
    var destination = (auto.IsEmail ? "mailto:" : "") + auto.Url;
    AddValueFragments(MarkdownValueKind.Destination, destination, autoId);
    AddTextPieces(auto.Url, autoId, MarkdownTextKind.Text, range);
    FinishContext(autoId);
  }

  void AddLiteralSource(int parent, MarkdownSourceRange range) =>
    AddTextPieces(source.Substring(range.Start, range.End - range.Start), parent, MarkdownTextKind.Literal, range);

  int AddContext(MarkdownElementKind kind, int parent, MarkdownSourceRange range) {
    cancellation.ThrowIfCancellationRequested();
    var id = contexts.Count;
    contexts.Add(new(kind, parent, range, pieces.Count, rebuildValues?.Count ?? values.Count));
    if (parent < 0) return id;
    var parentContext = contexts[parent];
    if (parentContext.LastChild is var previous and >= 0)
      contexts[previous] = contexts[previous] with { NextSibling = id };
    contexts[parent] = parentContext with {
      FirstChild = parentContext.ChildCount == 0 ? id : parentContext.FirstChild,
      LastChild = id,
      ChildCount = checked(parentContext.ChildCount + 1)
    };
    return id;
  }

  void FinishContext(int id) => contexts[id] = contexts[id] with { PieceCount = pieces.Count - contexts[id].FirstPiece };

  void AddValueFragments(MarkdownValueKind kind, string text, int id) {
    if (boundedAttributes && !FitsAttribute(kind, text)) return;
    if (rebuildValues is not null) {
      rebuildValues.Add(new(kind, text));
      contexts[id] = contexts[id] with { ValueCount = rebuildValues.Count - contexts[id].FirstValue };
      return;
    }
    var part = 0;
    if (text.Length == 0) values.Add(new(kind, "", 0, false));
    for (var offset = 0; offset < text.Length;) {
      var length = FragmentLength(text, offset);
      values.Add(new(kind, new string(text.AsSpan(offset, length)), part++, offset + length < text.Length));
      offset += length;
    }
    contexts[id] = contexts[id] with { ValueCount = values.Count - contexts[id].FirstValue };
  }

  static bool FitsAttribute(MarkdownValueKind kind, string text) {
    if (kind is MarkdownValueKind.OrderedStart or MarkdownValueKind.ImageKey) return true;
    int limit = kind == MarkdownValueKind.Destination ? MaximumLinkBytes : MaximumOtherAttributeBytes;
    // JSON may escape any UTF-16 unit to six ASCII bytes. Cheap for short
    // values; measure rather than truncating attributes near the limit.
    return text.Length <= limit / 6 || (text.Length <= limit && JsonEncodedText.Encode(text).EncodedUtf8Bytes.Length <= limit);
  }

  void AddTextPieces(string text, int parent, MarkdownTextKind kind, MarkdownSourceRange range, bool allowExact = true) {
    var exact = allowExact && range.End - range.Start == text.Length && source.AsSpan(range.Start, text.Length).SequenceEqual(text);
    var part = 0;
    for (var offset = 0; offset < text.Length;) {
      var length = FragmentLength(text, offset);
      if (projection && kind == MarkdownTextKind.Text && offset + length < text.Length) {
        for (var boundary = length; boundary > length - 32 && boundary > 0; boundary--) {
          if (!char.IsWhiteSpace(text[offset + boundary - 1])) continue;
          length = boundary;
          break;
        }
      }
      var fragmentRange = exact ? new MarkdownSourceRange(range.Start + offset, range.Start + offset + length) : range;
      AddPiece(parent, kind, new string(text.AsSpan(offset, length)), fragmentRange,
        exact ? MarkdownSourceMapping.Exact : MarkdownSourceMapping.Containing, part++, offset + length < text.Length);
      offset += length;
    }
  }

  void AddPiece(int parent, MarkdownTextKind kind, string text, MarkdownSourceRange range, MarkdownSourceMapping mapping, int part, bool continued) =>
    pieces.Add(new(pieces.Count, parent, kind, text, sourceMap.Convert(range), mapping, part, continued));

  internal static int FragmentLength(string text, int offset) {
    var length = Math.Min(FragmentChars, text.Length - offset);
    if (char.IsHighSurrogate(text[offset + length - 1])) length--;
    return length;
  }

  MarkdownSourceRange Range(MarkdownObject node, int parent) {
    var span = node.Span;
    if (span.Start >= 0 && span.End >= span.Start && span.End < source.Length)
      return new(span.Start, span.End + 1);
    // Empty root syntax (for example a streamed ATX heading with no text)
    // must not inherit the entire document when a projected suffix is reparsed.
    if (projection && parent == 0 && span.Start >= 0 && span.Start <= source.Length)
      return new(span.Start, span.Start);
    // Empty/padded table cells have no original characters. Their context range
    // is their containing row, not an invented zero-offset exact source location.
    return contexts[parent].Source;
  }

  HashSet<int> ReferencePackingRoots(MarkdownRenderData data) {
    const int maximumRootBytes = 4 * 1024;
    var result = new HashSet<int>();
    for (var id = contexts[0].FirstChild; id >= 0; id = contexts[id].NextSibling) {
      var root = contexts[id];
      var (start, end) = root.Source;
      if (root.Kind is not (MarkdownElementKind.Paragraph or MarkdownElementKind.Heading)
          || data.Contexts[id].Source.End - data.Contexts[id].Source.Start > maximumRootBytes
          || (start > 0 && source[start - 1] is not ('\r' or '\n'))) continue;
      var syntax = source.AsSpan(start, end - start);
      // Markdig's pipe extension can change the pre-inline block tree. A
      // plain leaf has no such dependency, so its original root is replayable.
      if (syntax.Contains('[') && !syntax.Contains('|')) result.Add(id);
    }
    return result;
  }

  MarkdownRenderData Finish() {
    var frozen = new MarkdownRenderContext[contexts.Count];
    for (var index = 0; index < frozen.Length; index++)
      frozen[index] = contexts[index].Freeze(index, sourceMap);
    return new(sourceMap.Length, pieces.ToArray(), frozen, values.ToArray()) { RebuildValues = rebuildValues?.ToArray(), InlineAttributes = boundedAttributes };
  }

  static void CheckDepth(int depth) {
    if (depth > MaximumDepth) throw new MarkdownAncestryLimitException();
  }

  static NotSupportedException Unsupported(MarkdownObject node) => new($"Unsupported Markdown node: {node.GetType().Name}.");
}
