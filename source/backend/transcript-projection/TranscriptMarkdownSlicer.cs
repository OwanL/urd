using Urd.Core.MarkdownRendering;

namespace Urd.Core.TranscriptProjection;

// Preferred cuts are between rows, code lines, items or other syntax units.
// If the entire unit cannot fit in an empty slice, descend until bounded atoms fit.
internal sealed class TranscriptMarkdownSlicer(MarkdownRenderData data, TranscriptMarkdownIdentity identity,
    int sourceOffset, int firstOrder, TranscriptSupportCapture? capture, CancellationToken cancellation) : IDisposable {
  readonly TranscriptMarkdownSlice layout = new(data, sourceOffset, capture is not null, cancellation);
  readonly Dictionary<int, int> anchorOccurrences = data.PriorAnchorOccurrences is { } prior
      ? new() { [prior.Start] = prior.Count } : [];
  readonly HashSet<int> publishedValues = [];
  int order = firstOrder;
  int? referenceRoot;

  internal IEnumerable<TranscriptMarkdownBlock> Slice() {
    foreach (var top in Children(0)) {
      bool isReferenceRoot = data.ReferencePackingRoots?.Contains(top) == true;
      var compound = isReferenceRoot || top == data.SeparateRoot || Compound(data.Contexts[top].Kind);
      if (compound && layout.HasRecords)
        foreach (var block in Flush()) yield return block;
      referenceRoot = isReferenceRoot ? checked(sourceOffset + data.Contexts[top].Source.Start) : null;
      foreach (var unit in PreferredUnits(top))
        foreach (var block in AddUnit(unit)) yield return block;
      if (compound && layout.HasRecords)
        foreach (var block in Flush()) yield return block;
    }
    if (layout.HasRecords)
      foreach (var block in Flush()) yield return block;
  }

  IEnumerable<TranscriptMarkdownBlock> AddUnit(Unit unit) {
    if (TryAdd(unit)) yield break;
    if (layout.HasRecords) {
      foreach (var block in Flush()) yield return block;
      if (TryAdd(unit)) yield break;
    }
    if (unit.IsAtom)
      throw new InvalidDataException("One Markdown atom and its ancestry exceed the render slice budget.");
    foreach (var child in Parts(unit.Context))
      foreach (var block in AddUnit(child)) yield return block;
  }

  bool TryAdd(Unit unit) {
    var checkpoint = layout.Checkpoint();
    if (TryAddAtoms(unit)) return true;
    layout.Rollback(checkpoint);
    return false;
  }

  // Match Parts' order without allocating an iterator and delegate for every branch.
  bool TryAddAtoms(Unit unit) {
    if (unit.IsAtom) return layout.TryAdd(unit.Context, unit.Piece);
    var context = data.Contexts[unit.Context];
    var next = context.FirstPiece;
    for (var child = context.FirstChild; child >= 0; child = data.Contexts[child].NextSibling) {
      var descriptor = data.Contexts[child];
      while (next < descriptor.FirstPiece)
        if (!layout.TryAdd(unit.Context, next++)) return false;
      if (!TryAddAtoms(new(child))) return false;
      next = descriptor.FirstPiece + descriptor.PieceCount;
    }
    while (next < context.FirstPiece + context.PieceCount)
      if (!layout.TryAdd(unit.Context, next++)) return false;
    return context.ChildCount != 0 || context.PieceCount != 0 || layout.TryAdd(unit.Context, Unit.Empty);
  }

  IEnumerable<Unit> PreferredUnits(int id) {
    var context = data.Contexts[id];
    if (context.Kind == MarkdownElementKind.Quote && context.ChildCount > 0 && context.PieceCount > 0) {
      foreach (var part in Parts(id)) {
        if (part.IsAtom) {
          yield return part;
          continue;
        }
        foreach (var unit in PreferredUnits(part.Context)) yield return unit;
      }
    } else if (context.Kind is MarkdownElementKind.Code or MarkdownElementKind.Table or MarkdownElementKind.List
        && context.ChildCount > 0) {
      foreach (var child in Children(id)) yield return new(child);
    } else {
      yield return new(id);
    }
  }

  IEnumerable<Unit> Parts(int id) {
    var context = data.Contexts[id];
    var next = context.FirstPiece;
    foreach (var child in Children(id)) {
      var descriptor = data.Contexts[child];
      while (next < descriptor.FirstPiece) yield return new(id, next++);
      yield return new(child);
      next = descriptor.FirstPiece + descriptor.PieceCount;
    }
    while (next < context.FirstPiece + context.PieceCount) yield return new(id, next++);
    if (context.ChildCount == 0 && context.PieceCount == 0) yield return new(id, Unit.Empty);
  }

  IEnumerable<int> Children(int id) {
    for (var child = data.Contexts[id].FirstChild; child >= 0; child = data.Contexts[child].NextSibling)
      yield return child;
  }

  static bool Compound(MarkdownElementKind kind) => kind is MarkdownElementKind.Code or MarkdownElementKind.Table
      or MarkdownElementKind.List or MarkdownElementKind.Quote or MarkdownElementKind.Html;

  IEnumerable<TranscriptMarkdownBlock> Flush() {
    var slice = layout.Take();
    foreach (var dependency in slice.Dependencies) {
      if (!dependency.Publish || !publishedValues.Add(dependency.FirstFragment)) continue;
      foreach (var block in ValueBlocks(dependency)) yield return block;
    }
    yield return Block(TranscriptMarkdownBlockKind.Markdown, slice.Source, slice.Geometry,
        slice.Contexts, slice.Text, slice.Values) with { LocalSupport = Capture(slice.Dependencies) };
  }

  Dictionary<TranscriptSupportKey, TranscriptMarkdownValue[]>? Capture(TranscriptMarkdownSlice.PreparedValue[] dependencies) {
    if (capture is null || dependencies.Length == 0) return null;
    if (capture.Observe is { } observe) {
      foreach (var dependency in dependencies)
        observe(TranscriptSupportKey.From(identity, dependency.Value), SupportParts(dependency));
      return null;
    }
    Dictionary<TranscriptSupportKey, TranscriptMarkdownValue[]>? retained = null;
    int remaining = TranscriptSupportCapture.HostBytes;
    foreach (var dependency in dependencies) {
      var key = TranscriptSupportKey.From(identity, dependency.Value);
      if (retained?.ContainsKey(key) == true) continue;
      int weight = dependency.RebuildText is { } text ? checked(2 * text.Length + 128) : 0;
      for (int part = 0; part < dependency.FragmentCount && weight <= remaining; part++)
        weight += 2 * data.Values[dependency.FirstFragment + part].Text.Length + 96;
      if (weight > remaining) continue;
      remaining -= weight;
      (retained ??= new()).Add(key, SupportParts(dependency).ToArray());
    }
    return retained;
  }

  IEnumerable<TranscriptMarkdownValue> SupportParts(TranscriptMarkdownSlice.PreparedValue dependency) =>
      ValueFragments(dependency).Select(fragment => dependency.Value with {
        Context = 0, Text = fragment.Text, Part = fragment.Part, Continued = fragment.Continued
      });

  IEnumerable<TranscriptMarkdownBlock> ValueBlocks(TranscriptMarkdownSlice.PreparedValue dependency) {
    var fragments = new List<TranscriptMarkdownValue>();
    var bytes = TranscriptMarkdownFormatter.HeaderBytes;
    foreach (var fragment in ValueFragments(dependency)) {
      cancellation.ThrowIfCancellationRequested();
      var value = dependency.Value with { Context = 0, Text = fragment.Text, Part = fragment.Part, Continued = fragment.Continued };
      var size = layout.Measure(value, TranscriptMarkdownJson.Default.TranscriptMarkdownValue) + 1;
      if (fragments.Count == TranscriptMarkdownFormatter.MaxRecords || bytes + size > TranscriptMarkdownFormatter.MaxEncodedBytes) {
        yield return Block(TranscriptMarkdownBlockKind.Value, value.Source, default, [], [], fragments.ToArray());
        fragments.Clear();
        bytes = TranscriptMarkdownFormatter.HeaderBytes;
      }
      fragments.Add(value);
      bytes += size;
    }
    if (fragments.Count > 0)
      yield return Block(TranscriptMarkdownBlockKind.Value, dependency.Value.Source, default, [], [], fragments.ToArray());
  }

  IEnumerable<MarkdownValueFragment> ValueFragments(TranscriptMarkdownSlice.PreparedValue dependency) {
    if (dependency.RebuildText is not { } text) {
      for (var index = 0; index < dependency.FragmentCount; index++)
        yield return data.Values[dependency.FirstFragment + index];
      yield break;
    }
    var part = 0;
    for (var offset = 0; offset < text.Length;) {
      int length = MarkdownParser.FragmentLength(text, offset);
      yield return new(dependency.Value.Kind, text.Substring(offset, length), part++, offset + length < text.Length);
      offset += length;
    }
  }

  TranscriptMarkdownBlock Block(TranscriptMarkdownBlockKind kind, MarkdownSourceRange source, TranscriptMarkdownGeometry geometry,
      TranscriptMarkdownContext[] contexts, TranscriptMarkdownText[] text, TranscriptMarkdownValue[] values) {
    // Edits replace the durable row, not its source in place. Retained rows
    // keep the same source keys even if their position in the chat changes.
    var occurrence = anchorOccurrences.GetValueOrDefault(source.Start);
    anchorOccurrences[source.Start] = occurrence + 1;
    var id = $"{identity.EntryId:N}:md:{source.Start:x8}:{occurrence:x8}";
    return new(id, TranscriptMarkdownFormatter.RepresentationVersion,
        identity, checked(order++), kind, source, "", geometry, contexts, text, values) { ReferenceRoot = referenceRoot };
  }

  public void Dispose() => layout.Dispose();

  readonly record struct Unit(int Context, int Piece = -1) {
    const int Branch = -1;
    internal const int Empty = -2;
    internal bool IsAtom => Piece != Branch;
  }
}
