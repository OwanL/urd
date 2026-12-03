namespace Urd.Core.MarkdownRendering;

// Projection and its synthetic checkpoint probes run synchronously on the
// formatter thread with a shared set of committed definitions.
internal readonly struct MarkdownReferenceScope : IDisposable {
  [ThreadStatic] static Stack<IReadOnlyDictionary<string, MarkdownReferenceDefinition>>? active;
  readonly Stack<IReadOnlyDictionary<string, MarkdownReferenceDefinition>> scopes;

  MarkdownReferenceScope(Stack<IReadOnlyDictionary<string, MarkdownReferenceDefinition>> scopes) => this.scopes = scopes;

  internal static IReadOnlyDictionary<string, MarkdownReferenceDefinition>? Current =>
      active is { Count: > 0 } scopes ? scopes.Peek() : null;

  internal static MarkdownReferenceScope Enter(IReadOnlyDictionary<string, MarkdownReferenceDefinition> definitions) {
    active ??= new();
    active.Push(definitions);
    return new(active);
  }

  public void Dispose() => scopes.Pop();
}
