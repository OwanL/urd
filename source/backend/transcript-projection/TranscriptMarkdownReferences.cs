using Urd.Core.MarkdownRendering;

namespace Urd.Core.TranscriptProjection;

// The append-only index retains labels and committed source ranges, never the
// text of a settled root. Unsupported shapes stay behind the reference gate.
internal sealed class TranscriptMarkdownReferences(TranscriptMarkdownIdentity identity, bool localImages, bool stamp, bool bounded, TranscriptSupportCapture? capture) {
  const int ReplayBudget = 8 * 1024;
  const int MetadataBudget = 1024 * 1024;
  const int RepairBudget = 64 * 1024;
  const int RepairRootBudget = 512;
  const long ExpandedRepairBudget = 16 * 1024 * 1024;
  const int RootCost = 128;
  const int EdgeCost = 64;
  long committedCost, mutableCost, dependencyCost;
  readonly Dictionary<string, MarkdownReferenceDefinition> committed = new(MarkdownReferenceSyntax.LabelComparer);
  readonly Dictionary<string, MarkdownReferenceDefinition> effective = new(MarkdownReferenceSyntax.LabelComparer);
  readonly Dictionary<string, Dependents> byLabel = new(MarkdownReferenceSyntax.LabelComparer);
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
    long nextCost = 0;
    if (info is not null)
      foreach (var definition in info.Definitions.Where(definition => !committed.ContainsKey(definition.Label)
          && next.TryAdd(definition.Label, definition))) {
        nextCost += DefinitionCost(definition);
        CheckBudget(committedCost + dependencyCost + nextCost);
      }

    var affected = new HashSet<Root>();
    long affectedBytes = 0;
    foreach (var (label, previous) in mutable) {
      if (next.TryGetValue(label, out var definition) && SameValue(previous, definition)) continue;
      if (!next.ContainsKey(label)) effective.Remove(label);
      AddDependents(label, affected, ref affectedBytes);
    }
    foreach (var (label, definition) in next) {
      effective[label] = definition;
      if (!mutable.ContainsKey(label)) AddDependents(label, affected, ref affectedBytes);
    }
    mutable = next;
    mutableCost = nextCost;
    if (affected.Count == 0) return null;

    // Any source byte may participate in a use, including repeated uses of a
    // label whose definition is already committed. Count all effective values
    // for every affected root rather than trying to infer uses from label sets.
    if (bounded) {
      long valueBytes = effective.Values.Sum(definition => 2L * ((definition.Url?.Length ?? 0) + (definition.Title?.Length ?? 0)));
      if (affectedBytes * valueBytes > ExpandedRepairBudget) throw new TranscriptSettlementRebuildException();
    }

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
    using var blocks = TranscriptMarkdownFormatter.SliceData(data, identity, from, 0, capture, cancellation).GetEnumerator();
    bool hasBlock = blocks.MoveNext();
    foreach (var root in run) {
      var replacement = new List<TranscriptMarkdownBlock>();
      while (hasBlock && blocks.Current.ReferenceRoot == root.Source.Start) {
        var block = blocks.Current with { Order = checked(root.FirstOrder + replacement.Count) };
        replacement.Add(stamp ? TranscriptMarkdownFormatter.Stamp(block) : block);
        hasBlock = blocks.MoveNext();
      }
      if (replacement.Count == 0) throw new TranscriptSettlementRebuildException();
      repairs.Add(new(root.FirstOrder, root.Count, replacement, root.LayoutOffsets));
      long priorCost = root.RetainedCost;
      root.LayoutOffsets = FindLayoutOffsets(replacement);
      dependencyCost += root.RetainedCost - priorCost;
      CheckBudget(committedCost + mutableCost + dependencyCost);
      root.Count = replacement.Count;
      if (ranges is not null)
        foreach (var range in ranges[root.Source.Start - from]) IndexLabels(root, range.Labels);
    }
    if (hasBlock) throw new TranscriptSettlementRebuildException();
  }

  // Both stages are permitted only at a proven structural seam. A partially
  // typed definition may be valid at EOF, but can still change or disappear.
  internal static bool CanCommit(MarkdownRenderData data, int throughBytes) => data.References is not { } info
      || !info.Definitions.Any(definition => definition.Source.Start < throughBytes && definition.Source.End > throughBytes);

  internal void Commit(MarkdownRenderData data, int offset, int throughBytes, ReadOnlySpan<TranscriptMarkdownBlock> blocks) {
    if (data.References is not { } info) return;
    foreach (var definition in info.Definitions) {
      if (definition.Source.End > throughBytes || committed.ContainsKey(definition.Label)) continue;
      if (mutable.Remove(definition.Label, out var previous)) mutableCost -= DefinitionCost(previous);
      committedCost += DefinitionCost(definition);
      CheckBudget(committedCost + mutableCost + dependencyCost);
      committed.Add(definition.Label, definition);
      effective[definition.Label] = definition;
      if (!byLabel.Remove(definition.Label, out var dependents)) continue;
      dependencyCost -= dependents.Cost;
      foreach (var root in dependents.Roots) {
        dependencyCost -= EdgeCost;
        if (--root.UnresolvedLabels == 0) {
          dependencyCost -= root.RetainedCost;
          roots.Remove(root.Source.Start);
        }
      }
    }

    // Packing isolates each admitted root, including any detached value blocks.
    if (data.ReferencePackingRoots is not { Count: > 0 }) return;
    var ranges = info.Roots.ToDictionary(root => root.Source.Start);
    for (var index = 0; index < blocks.Length;) {
      int first = index++;
      if (blocks[first].ReferenceRoot is not int origin || !ranges.TryGetValue(origin - offset, out var syntax)) continue;
      while (index < blocks.Length && blocks[index].ReferenceRoot == origin) index++;
      if (syntax.Source.End > throughBytes) throw new TranscriptSettlementRebuildException();
      var group = blocks[first..index];
      var layoutOffsets = new List<int>();
      for (int at = 0; at < group.Length; at++)
        if (group[at].Kind == TranscriptMarkdownBlockKind.Markdown) layoutOffsets.Add(at);
      Track(syntax, offset, blocks[first].Order, index - first, layoutOffsets.ToArray());
    }
  }

  static int[] FindLayoutOffsets(List<TranscriptMarkdownBlock> blocks) => blocks
      .Where(block => block.Kind == TranscriptMarkdownBlockKind.Markdown)
      .Select(block => block.Order - blocks[0].Order).ToArray();

  void Track(MarkdownReferenceRoot syntax, int offset, int firstOrder, int count, int[] layoutOffsets) {
    var root = new Root(new(offset + syntax.Source.Start, offset + syntax.Source.End), firstOrder, count, layoutOffsets);
    IndexLabels(root, syntax.Labels);
    if (root.UnresolvedLabels != 0) roots.Add(root.Source.Start, root);
  }

  void IndexLabels(Root root, IReadOnlySet<string> labels) {
    foreach (string label in labels) {
      if (committed.ContainsKey(label)) continue;
      if (!byLabel.TryGetValue(label, out var dependents)) {
        dependencyCost += LabelCost(label);
        CheckBudget(committedCost + mutableCost + dependencyCost);
        dependents = new(LabelCost(label));
        byLabel.Add(label, dependents);
      }
      if (dependents.Roots.Add(root)) {
        dependencyCost += EdgeCost + (root.UnresolvedLabels == 0 ? root.RetainedCost : 0);
        CheckBudget(committedCost + mutableCost + dependencyCost);
        root.UnresolvedLabels++;
      }
    }
  }

  void AddDependents(string label, HashSet<Root> affected, ref long affectedBytes) {
    if (!byLabel.TryGetValue(label, out var dependents)) return;
    foreach (var root in dependents.Roots) {
      if (!affected.Add(root)) continue;
      // Allow for the short gaps included when adjacent roots are replayed together.
      affectedBytes += (long)root.Source.End - root.Source.Start + 4;
      if (bounded && (affectedBytes > RepairBudget || affected.Count > RepairRootBudget))
        throw new TranscriptSettlementRebuildException();
    }
  }

  static long DefinitionCost(MarkdownReferenceDefinition definition) =>
      256L + 2L * (definition.Label.Length + (definition.Url?.Length ?? 0) + (definition.Title?.Length ?? 0));

  static long LabelCost(string label) => 128L + 2L * label.Length;

  void CheckBudget(long cost) {
    if (bounded && cost > MetadataBudget) throw new TranscriptSettlementRebuildException();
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

  sealed class Dependents(long cost) {
    internal long Cost { get; } = cost;
    internal HashSet<Root> Roots { get; } = [];
  }

  sealed class Root(MarkdownSourceRange source, int firstOrder, int count, int[] layoutOffsets) {
    internal MarkdownSourceRange Source { get; } = source;
    internal int FirstOrder { get; set; } = firstOrder;
    internal int Count { get; set; } = count;
    internal int[] LayoutOffsets { get; set; } = layoutOffsets;
    internal long RetainedCost => RootCost + LayoutOffsets.LongLength * sizeof(int);
    internal int UnresolvedLabels { get; set; }
  }
}
