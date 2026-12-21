using Microsoft.Extensions.AI;
using Urd.Core.MarkdownRendering;

namespace Urd.Core.Sessions;

// One ask_user invocation owns its reservation, including cancellation before publication.
internal sealed class PendingQuestionImages(QuestionImageBudget budget, Guid? executionId) : IDisposable {
  private const int MaxImages = 8;
  private const int MaxBytes = 16 * 1024 * 1024;
  private readonly Dictionary<string, DataContent> images = new(StringComparer.Ordinal);
  private int retainedBytes;

  internal Guid? ExecutionId => executionId;
  internal DataContent? Read(string key) => images.GetValueOrDefault(key);

  internal IReadOnlyList<PendingUserQuestionImage> Capture(string context, string? workingDirectory,
      CancellationToken cancellation) {
    var descriptors = new List<PendingUserQuestionImage>();
    int remaining = budget.Reserve(MaxBytes);
    try {
      foreach (var target in MarkdownParser.ReadImageTargets(context).DistinctBy(target => target.Key).Take(MaxImages)) {
        cancellation.ThrowIfCancellationRequested();
        if (remaining == 0)
          break;
        var captured = MarkdownImageCapture.ForQuestion(target.Destination, workingDirectory, remaining, cancellation);
        if (captured is not { } image)
          continue;
        int bytes = image.Image.Data.Length;
        images.Add(target.Key, image.Image);
        remaining -= bytes;
        retainedBytes += bytes;
        descriptors.Add(new(target.Key, bytes, image.Width, image.Height));
      }
      return descriptors.AsReadOnly();
    } finally {
      budget.Release(remaining);
    }
  }

  public void Dispose() {
    images.Clear();
    budget.Release(retainedBytes);
    retainedBytes = 0;
  }
}
