using System.Globalization;
using System.Text.Json;
using Urd.Core.Execution;

namespace Urd.Core.Tools;

// Session-local label for the model, separate from the provider's call ID.
internal readonly record struct BackgroundCall(string Name, long Number) {
  internal string Id {
    get {
      string name = Name.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029')
          ? JsonEncodedText.Encode(Name).ToString() : Name;
      return string.Create(CultureInfo.InvariantCulture, $"{name}#{Number}");
    }
  }

  internal string Started => $"Started {Id}";

  internal string CompletionHeader(ExecutionOutcome outcome) => outcome switch {
    ExecutionOutcome.Completed => $"{Id} completed:\n",
    ExecutionOutcome.Failed => $"{Id} failed:\n",
    ExecutionOutcome.Cancelled => $"{Id} cancelled:\n",
    _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, null)
  };
}
