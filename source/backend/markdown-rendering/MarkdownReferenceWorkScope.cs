namespace Urd.Core.MarkdownRendering;

// Optional projection-only observer. It runs before Markdig expands a candidate
// reference, and deliberately counts lookups even when they do not become links.
internal readonly struct MarkdownReferenceWorkScope : IDisposable {
  [ThreadStatic] static Stack<Action<string?, string?>>? active;
  readonly Stack<Action<string?, string?>> scopes;

  MarkdownReferenceWorkScope(Stack<Action<string?, string?>> scopes) => this.scopes = scopes;

  internal static MarkdownReferenceWorkScope Enter(Action<string?, string?> observer) {
    active ??= new();
    active.Push(observer);
    return new(active);
  }

  internal static bool IsActive => active is { Count: > 0 };
  internal static void Observe(string? url, string? title) {
    if (active is { Count: > 0 } scopes) scopes.Peek()(url, title);
  }
  public void Dispose() => scopes.Pop();
}
