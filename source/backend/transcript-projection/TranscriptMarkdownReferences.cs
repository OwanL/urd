using Urd.Core.MarkdownRendering;

namespace Urd.Core.TranscriptProjection;

// The append-only index retains labels and committed source ranges, never the
// text of a settled root. Unsupported shapes stay behind the reference gate.
internal sealed class TranscriptMarkdownReferences(TranscriptMarkdownIdentity identity, bool localImages, bool stamp) {
  const int ReplayBudget = 8 * 1024;
  readonly Dictionary<string, MarkdownReferenceDefinition> committed = new(MarkdownReferenceSyntax.LabelComparer);
  readonly Dictionary<string, MarkdownReferenceDefinition> effective = new(MarkdownReferenceSyntax.LabelComparer);
  readonly Dictionary<string, HashSet<Root>> byLabel = new(MarkdownReferenceSyntax.LabelComparer);
  readonly SortedDictionary<int, Root> roots = new();
  Dictionary<string, MarkdownReferenceDefinition> mutable = new(MarkdownReferenceSyntax.LabelComparer);

  internal MarkdownReferenceScope BeginParse() => MarkdownReferenceScope.Enter(committed);
  internal int? FirstProvisionalOrder => roots.Count == 0 ? null : roots.First().Value.FirstOrder;

  internal static int FindBarrier(string input, MarkdownRenderData data) {
    if (data.References is not { } info) return TranscriptMarkdownReferenceGate.FindBarrier(input, data);
    var coverage = info.Definitions.Select(definition => definition.Source);
    if (data.ReferencePackingRoots is { } packed)
      coverage = coverage.Concat(packed.Select(id => data.Contexts[id].Source));
    return TranscriptMarkdownReferenceGate.FindBarrier(input, data, coverage: coverage.OrderBy(range => range.Start).ToArray());
  }

  internal IReadOnlyList<TranscriptMarkdownReferenceRepair>? Observe(MarkdownReferenceInfo? info,
      Func<int, int, string> readRange, ref long formattedBytes, CancellationToken cancellation) {
    var next = new Dictionary<string, MarkdownReferenceDefinition>(MarkdownReferenceSyntax.LabelComparer);
    if (info is not null)
      foreach (var definition in info.Definitions.Where(definition => !committed.ContainsKey(definition.Label)))
        next.TryAdd(definition.Label, definition);

    var affected = new HashSet<Root>();
    foreach (var (label, previous) in mutable) {
      if (next.TryGetValue(label, out var definition) && SameValue(previous, definition)) continue;
      if (!next.ContainsKey(label)) effective.Remove(label);
      AddDependents(label, affected);
    }
    foreach (var (label, definition) in next) {
      effective[label] = definition;
      if (!mutable.ContainsKey(label)) AddDependents(label, affected);
    }
    mutable = next;
    if (affected.Count == 0) return null;

    var repairs = new List<TranscriptMarkdownReferenceRepair>(affected.Count);
    var ordered = affected.OrderBy(root => root.Source.Start).ToArray();
    for (int from = 0; from < ordered.Length;) {
      int to = from + 1;
      while (to < ordered.Length && ordered[to].Source.Start - ordered[to - 1].Source.End <= 4
          && ordered[to].Source.End - ordered[from].Source.Start <= ReplayBudget) to++;
      Replay(ordered.AsSpan(from, to - from), readRange, repairs, ref formattedBytes, cancellation);
      from = to;
    }
    if (repairs.Any(repair => repair.Delta != 0)) Rerank(repairs);
    repairs.Reverse();
    return repairs;
  }

  void Replay(ReadOnlySpan<Root> run, Func<int, int, string> readRange, List<TranscriptMarkdownReferenceRepair> repairs,
      ref long formattedBytes, CancellationToken cancellation) {
    cancellation.ThrowIfCancellationRequested();
    int from = run[0].Source.Start, through = run[^1].Source.End;
    string input = readRange(from, through);
    formattedBytes += through - from;
    var data = MarkdownParser.ParseProjection(input, localImages, effective, cancellation);
    var ranges = data.References?.Roots.ToLookup(root => root.Source.Start);
    using var blocks = TranscriptMarkdownFormatter.SliceData(data, identity, from, 0, cancellation).GetEnumerator();
    bool hasBlock = blocks.MoveNext();
    foreach (var root in run) {
      var replacement = new List<TranscriptMarkdownBlock>();
      while (hasBlock && blocks.Current.ReferenceRoot == root.Source.Start) {
        var block = blocks.Current with { Order = checked(root.FirstOrder + replacement.Count) };
        replacement.Add(stamp ? TranscriptMarkdownFormatter.Stamp(block) : block);
        hasBlock = blocks.MoveNext();
      }
      if (replacement.Count == 0) throw new InvalidDataException("A settled Markdown reference range changed its root boundary.");
      repairs.Add(new(root.FirstOrder, root.Count, replacement));
      root.Count = replacement.Count;
      if (ranges is not null)
        foreach (var range in ranges[root.Source.Start - from]) IndexLabels(root, range.Labels);
    }
    if (hasBlock) throw new InvalidDataException("A settled Markdown reference repair introduced an unexpected root.");
  }

  // Both stages are permitted only at a proven structural seam. A partially
  // typed definition may be valid at EOF, but can still change or disappear.
  internal static bool CanCommit(MarkdownRenderData data, int throughBytes) => data.References is not { } info
      || !info.Definitions.Any(definition => definition.Source.Start < throughBytes && definition.Source.End > throughBytes);

  internal void Commit(MarkdownRenderData data, int offset, int throughBytes, ReadOnlySpan<TranscriptMarkdownBlock> blocks) {
    if (data.References is not { } info) return;
    foreach (var definition in info.Definitions) {
      if (definition.Source.End > throughBytes || !committed.TryAdd(definition.Label, definition)) continue;
      effective[definition.Label] = definition;
      mutable.Remove(definition.Label);
      if (!byLabel.Remove(definition.Label, out var dependents)) continue;
      foreach (var root in dependents)
        if (--root.UnresolvedLabels == 0) roots.Remove(root.Source.Start);
    }

    // Packing isolates each admitted root, including any detached value blocks.
    if (data.ReferencePackingRoots is not { Count: > 0 }) return;
    var ranges = info.Roots.ToDictionary(root => root.Source.Start);
    for (var index = 0; index < blocks.Length;) {
      int first = index++;
      if (blocks[first].ReferenceRoot is not int origin || !ranges.TryGetValue(origin - offset, out var syntax)) continue;
      while (index < blocks.Length && blocks[index].ReferenceRoot == origin) index++;
      if (syntax.Source.End > throughBytes) throw new InvalidDataException("A Markdown repair root was only partly settled.");
      Track(syntax, offset, blocks[first].Order, index - first);
    }
  }

  void Track(MarkdownReferenceRoot syntax, int offset, int firstOrder, int count) {
    var root = new Root(new(offset + syntax.Source.Start, offset + syntax.Source.End), firstOrder, count);
    IndexLabels(root, syntax.Labels);
    if (root.UnresolvedLabels != 0) roots.Add(root.Source.Start, root);
  }

  void IndexLabels(Root root, IReadOnlySet<string> labels) {
    foreach (string label in labels) {
      if (committed.ContainsKey(label)) continue;
      if (!byLabel.TryGetValue(label, out var dependents)) {
        dependents = [];
        byLabel.Add(label, dependents);
      }
      if (dependents.Add(root)) root.UnresolvedLabels++;
    }
  }

  void AddDependents(string label, HashSet<Root> affected) {
    if (byLabel.TryGetValue(label, out var dependents)) affected.UnionWith(dependents);
  }

  void Rerank(List<TranscriptMarkdownReferenceRepair> repairs) {
    int index = 0, delta = 0;
    foreach (var root in roots.Values) {
      while (index < repairs.Count && repairs[index].FirstOrder < root.FirstOrder)
        delta += repairs[index++].Delta;
      root.FirstOrder += delta;
    }
  }

  static bool SameValue(MarkdownReferenceDefinition first, MarkdownReferenceDefinition next) =>
      string.Equals(first.Url, next.Url, StringComparison.Ordinal) && string.Equals(first.Title, next.Title, StringComparison.Ordinal);

  sealed class Root(MarkdownSourceRange source, int firstOrder, int count) {
    internal MarkdownSourceRange Source { get; } = source;
    internal int FirstOrder { get; set; } = firstOrder;
    internal int Count { get; set; } = count;
    internal int UnresolvedLabels { get; set; }
  }
}
