using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Urd.Core.MarkdownRendering;

namespace Urd.Core.TranscriptProjection;

internal sealed class TranscriptMarkdownSlice : IDisposable {
  readonly MarkdownRenderData data;
  readonly int sourceOffset;
  readonly CancellationToken cancellation;
  readonly bool captureSupport;
  readonly AtomRange[] atoms;
  readonly ArrayBufferWriter<byte> scratch = new(1024);
  readonly Utf8JsonWriter writer;
  readonly List<(int OriginalId, TranscriptMarkdownContext Context)> contexts = [];
  readonly Dictionary<int, int> contextIds = [];
  readonly List<TranscriptMarkdownText> text = [];
  readonly List<TranscriptMarkdownValue> values = [];
  readonly List<PreparedValue> dependencies = [];
  readonly Dictionary<int, PreparedValue[]> prepared = [];
  readonly Dictionary<string, string> rebuildValueKeys = new(ReferenceEqualityComparer.Instance);
  int bytes = TranscriptMarkdownFormatter.HeaderBytes;
  int textBytes;
  int lineBreaks;
  long firstAtom = long.MaxValue;
  long lastAtom = -1;
  MarkdownSourceRange source = new(int.MaxValue, 0);

  internal TranscriptMarkdownSlice(MarkdownRenderData data, int sourceOffset, bool captureSupport, CancellationToken cancellation) {
    this.data = data;
    this.sourceOffset = sourceOffset;
    this.cancellation = cancellation;
    this.captureSupport = captureSupport;
    atoms = IndexAtoms(data.Contexts, data.PriorContentContexts, data.FutureContentContexts);
    writer = new(scratch);
  }

  internal bool HasRecords => contexts.Count > 0;

  internal State Checkpoint() => new(contexts.Count, text.Count, values.Count, dependencies.Count,
      bytes, textBytes, lineBreaks, firstAtom, lastAtom, source);

  internal void Rollback(State state) {
    for (var index = contexts.Count - 1; index >= state.Contexts; index--)
      contextIds.Remove(contexts[index].OriginalId);
    contexts.RemoveRange(state.Contexts, contexts.Count - state.Contexts);
    text.RemoveRange(state.Text, text.Count - state.Text);
    values.RemoveRange(state.Values, values.Count - state.Values);
    dependencies.RemoveRange(state.Dependencies, dependencies.Count - state.Dependencies);
    (bytes, textBytes, lineBreaks, firstAtom, lastAtom, source) =
        (state.Bytes, state.TextBytes, state.LineBreaks, state.FirstAtom, state.LastAtom, state.Source);
  }

  internal bool TryAdd(int contextId, int pieceId) {
    var original = pieceId < 0 ? null : data.Pieces[pieceId];
    var length = original is null ? 0 : Encoding.UTF8.GetByteCount(original.Text);
    if (textBytes + length > TranscriptMarkdownFormatter.TargetSourceBytes) return false;
    var localContext = AddContext(contextId);
    if (localContext < 0) return false;
    if (original is not null) {
      var piece = new TranscriptMarkdownText(localContext, original.Kind, original.Text, Shift(original.Source),
          original.Mapping, original.Part, original.Continued);
      if (!Reserve(piece, TranscriptMarkdownJson.Default.TranscriptMarkdownText)) return false;
      text.Add(piece);
      textBytes += length;
      lineBreaks += original.Text.AsSpan().Count('\n');
    }
    var position = original is null ? atoms[contextId].First : AtomPosition(pieceId, int.MaxValue);
    firstAtom = Math.Min(firstAtom, position);
    lastAtom = position;
    Cover(contextId, original, position);
    return true;
  }

  void Cover(int id, MarkdownTextPiece? piece, long position) {
    Include(piece?.Source ?? data.Contexts[id].Source);
    for (; id > 0; id = data.Contexts[id].Parent) {
      var context = data.Contexts[id];
      // Structural punctuation belongs only to the slice on that boundary.
      // Other slices cover their records, not the whole open container.
      if (position == atoms[id].First) Include(new(context.Source.Start, context.Source.Start));
      if (position == atoms[id].Last) Include(new(context.Source.End, context.Source.End));
    }
  }

  void Include(MarkdownSourceRange span) => source = new(Math.Min(source.Start, span.Start), Math.Max(source.End, span.End));

  int AddContext(int id) {
    if (id == 0) return 0;
    if (contextIds.TryGetValue(id, out var local)) return local;
    var original = data.Contexts[id];
    var parent = AddContext(original.Parent);
    if (parent < 0) return -1;
    var flags = (original.Ordered ? TranscriptMarkdownContextState.Ordered : 0)
        | (original.Loose ? TranscriptMarkdownContextState.Loose : 0)
        | (original.Header ? TranscriptMarkdownContextState.Header : 0);
    var descriptor = new TranscriptMarkdownContext(original.Kind, Shift(original.Source.Start), parent, text.Count,
        original.Position, Detail(original), flags);
    // Either continuation flag may be needed when the slice closes. Reserve
    // their largest wire representation so that sealing never overflows.
    var reserveFlags = atoms[id].First == atoms[id].Last ? flags
        : flags | TranscriptMarkdownContextState.ContinuesBefore | TranscriptMarkdownContextState.ContinuesAfter;
    if (!Reserve(descriptor with { Flags = reserveFlags }, TranscriptMarkdownJson.Default.TranscriptMarkdownContext)) return -1;
    contexts.Add((id, descriptor));
    local = contexts.Count;
    contextIds.Add(id, local);
    foreach (var metadata in Metadata(original)) {
      var value = metadata.Value with { Context = local };
      if (!Reserve(value, TranscriptMarkdownJson.Default.TranscriptMarkdownValue)) return -1;
      values.Add(value);
      // Resumed fence metadata still references the original value records.
      if (metadata.Value.Key is not null) {
        bool publish = original.Kind != MarkdownElementKind.Code || !data.PriorContentContexts.AsSpan().Contains(id);
        if (publish || captureSupport) dependencies.Add(metadata with { Publish = publish });
      }
    }
    return local;
  }

  int Detail(MarkdownRenderContext context) => context.Kind switch {
    MarkdownElementKind.Heading => context.Level,
    MarkdownElementKind.List when context.Ordered => int.Parse(
        data.RebuildValues?[context.FirstValue].Text ?? data.Values[context.FirstValue].Text, CultureInfo.InvariantCulture),
    MarkdownElementKind.Table when context.FirstChild >= 0 => data.Contexts[context.FirstChild].ChildCount,
    MarkdownElementKind.Cell => (int)context.Alignment,
    _ => 0
  };

  PreparedValue[] Metadata(MarkdownRenderContext context) {
    if (context.ValueCount == 0 || context.Kind == MarkdownElementKind.List) return [];
    if (prepared.TryGetValue(context.Id, out var result)) return result;
    var owner = Shift(context.Kind == MarkdownElementKind.Code
        ? new(context.Source.Start, context.Source.Start) : context.Source);
    result = data.RebuildValues is { } raw ? PrepareRebuildValues(raw, context, owner) : PrepareFragments(context, owner);
    if (prepared.Count == 256) prepared.Clear();
    prepared.Add(context.Id, result);
    return result;
  }

  PreparedValue[] PrepareFragments(MarkdownRenderContext context, MarkdownSourceRange owner) {
    var metadata = new List<PreparedValue>();
    var end = context.FirstValue + context.ValueCount;
    for (var start = context.FirstValue; start < end;) {
      var next = start + 1;
      while (next < end && data.Values[next].Part > 0) next++;
      var fragments = data.Values.AsSpan(start, next - start);
      var kind = fragments[0].Kind;
      metadata.Add(fragments.Length <= 2
          ? new(new(0, kind, JoinShortValue(fragments), owner), 0, 0)
          : new(new(0, kind, "", owner, Key(fragments)), start, fragments.Length));
      start = next;
    }
    return metadata.ToArray();
  }

  PreparedValue[] PrepareRebuildValues(MarkdownRebuildValue[] raw, MarkdownRenderContext context, MarkdownSourceRange owner) {
    var metadata = new PreparedValue[context.ValueCount];
    for (var part = 0; part < metadata.Length; part++) {
      var index = context.FirstValue + part;
      var (kind, value) = raw[index];
      var external = !data.InlineAttributes && value.Length > MarkdownParser.FragmentChars &&
          value.Length > MarkdownParser.FragmentChars + MarkdownParser.FragmentLength(value, 0);
      metadata[part] = external
          ? new(new(0, kind, "", owner, RebuildValueKey(value)), index, 0, value)
          : new(new(0, kind, value, owner), 0, 0);
    }
    return metadata;
  }

  string RebuildValueKey(string text) {
    if (rebuildValueKeys.TryGetValue(text, out var key)) return key;
    // Keep repeated definition lookups cheap without retaining a history-sized hash table.
    if (rebuildValueKeys.Count == 32) rebuildValueKeys.Clear();
    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    Span<byte> buffer = stackalloc byte[MarkdownParser.FragmentChars * 3];
    for (var offset = 0; offset < text.Length;) {
      cancellation.ThrowIfCancellationRequested();
      int length = MarkdownParser.FragmentLength(text, offset);
      int bytesWritten = Encoding.UTF8.GetBytes(text.AsSpan(offset, length), buffer);
      hash.AppendData(buffer[..bytesWritten]);
      offset += length;
    }
    key = Convert.ToHexString(hash.GetHashAndReset());
    rebuildValueKeys.Add(text, key);
    return key;
  }

  static string JoinShortValue(ReadOnlySpan<MarkdownValueFragment> fragments) => fragments.Length == 1
      ? fragments[0].Text : string.Concat(fragments[0].Text, fragments[1].Text);

  static string Key(ReadOnlySpan<MarkdownValueFragment> fragments) {
    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    Span<byte> buffer = stackalloc byte[MarkdownParser.FragmentChars * 3];
    foreach (var fragment in fragments) {
      var length = Encoding.UTF8.GetBytes(fragment.Text, buffer);
      hash.AppendData(buffer[..length]);
    }
    return Convert.ToHexString(hash.GetHashAndReset());
  }

  bool Reserve<T>(T record, JsonTypeInfo<T> type) {
    if (contexts.Count + text.Count + values.Count >= TranscriptMarkdownFormatter.MaxRecords) return false;
    var size = Measure(record, type) + 1; // Includes a conservative array separator.
    if (bytes + size > TranscriptMarkdownFormatter.MaxEncodedBytes) return false;
    bytes += size;
    return true;
  }

  internal int Measure<T>(T record, JsonTypeInfo<T> type) {
    scratch.ResetWrittenCount();
    writer.Reset(scratch);
    JsonSerializer.Serialize(writer, record, type);
    writer.Flush();
    return scratch.WrittenCount;
  }

  MarkdownSourceRange Shift(MarkdownSourceRange span) => new(Shift(span.Start), Shift(span.End));
  int Shift(int position) => checked(position + sourceOffset);

  internal Payload Take() {
    var payload = new Payload(Shift(source), new(textBytes, lineBreaks),
        contexts.Select(FinalContext).ToArray(), text.ToArray(), values.ToArray(), dependencies.ToArray());
    Rollback(new(0, 0, 0, 0, TranscriptMarkdownFormatter.HeaderBytes, 0, 0, long.MaxValue, -1, new(int.MaxValue, 0)));
    return payload;
  }

  TranscriptMarkdownContext FinalContext((int OriginalId, TranscriptMarkdownContext Context) item) {
    var (id, descriptor) = item;
    var flags = descriptor.Flags;
    if (atoms[id].First < firstAtom) flags |= TranscriptMarkdownContextState.ContinuesBefore;
    if (atoms[id].Last > lastAtom) flags |= TranscriptMarkdownContextState.ContinuesAfter;
    return descriptor with { Flags = flags };
  }

  // Empty syntax nodes have no piece ID. Place them before the next real
  // piece and order ties by parser preorder, so even empty items continue.
  static long AtomPosition(int piece, int context) => ((long)piece << 32) | (uint)context;

  static AtomRange[] IndexAtoms(MarkdownRenderContext[] contexts, int[] priorContent, int[] futureContent) {
    var index = new AtomRange[contexts.Length];
    for (var id = contexts.Length - 1; id >= 0; id--) {
      var context = contexts[id];
      var first = long.MaxValue;
      var last = -1L;
      if (context.PieceCount > 0) {
        first = AtomPosition(context.FirstPiece, int.MaxValue);
        last = AtomPosition(context.FirstPiece + context.PieceCount - 1, int.MaxValue);
      }
      for (var child = context.FirstChild; child >= 0; child = contexts[child].NextSibling) {
        first = Math.Min(first, index[child].First);
        last = Math.Max(last, index[child].Last);
      }
      if (last < 0) first = last = AtomPosition(context.FirstPiece, id);
      if (priorContent.AsSpan().Contains(id)) first = -1;
      if (futureContent.AsSpan().Contains(id)) last = long.MaxValue;
      index[id] = new(first, last);
    }
    return index;
  }

  public void Dispose() => writer.Dispose();

  readonly record struct AtomRange(long First, long Last);

  internal readonly record struct State(int Contexts, int Text, int Values, int Dependencies, int Bytes,
      int TextBytes, int LineBreaks, long FirstAtom, long LastAtom, MarkdownSourceRange Source);
  internal readonly record struct PreparedValue(TranscriptMarkdownValue Value, int FirstFragment, int FragmentCount,
      string? RebuildText = null, bool Publish = true);
  internal sealed record Payload(MarkdownSourceRange Source, TranscriptMarkdownGeometry Geometry,
      TranscriptMarkdownContext[] Contexts, TranscriptMarkdownText[] Text, TranscriptMarkdownValue[] Values,
      PreparedValue[] Dependencies);
}
