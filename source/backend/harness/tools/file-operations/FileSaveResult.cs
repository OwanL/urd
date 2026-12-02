namespace Urd.Core.Tools;

// Only the file tools can confirm which side of the final replacement a stop reached.
internal sealed record FileSaveResult : ToolOutput {
  internal FileSaveResult(string text) : base(text, []) { }

  private FileSaveResult() : base("Interrupted. No file change was saved.", [], IsError: true) { }

  internal static FileSaveResult Interrupted { get; } = new() { CancellationObserved = true };
}
