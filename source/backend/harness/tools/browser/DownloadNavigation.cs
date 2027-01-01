using Microsoft.Playwright;

namespace Urd.Core.Tools;

// One GotoAsync. Chromium aborts the main request when it hands a response to the
// download manager. Either event can arrive first; BrowserInteraction serializes them.
internal sealed class DownloadNavigation(string url) {
  private readonly Uri requested = new(url);
  private readonly TaskCompletionSource<string> confirmed = new(TaskCreationOptions.RunContinuationsAsynchronously);
  private IDownload? started;

  internal IRequest? Aborted { get; private set; }

  internal bool DeferAbort(IRequest request) {
    if (Aborted is not null)
      return false;
    IRequest first = request;
    while (first.RedirectedFrom is { } previous)
      first = previous;
    // Request URLs omit fragments, while download URLs can include them.
    if (!requested.Equals(first.Url))
      return false;
    Aborted = request;
    ConfirmMatch();
    return true;
  }

  internal void Started(IDownload download) {
    started = download;
    ConfirmMatch();
  }

  private void ConfirmMatch() {
    if (Aborted is not null && started is not null
        && Uri.TryCreate(started.Url, UriKind.Absolute, out Uri? target) && target.Equals(Aborted.Url))
      confirmed.TrySetResult(started.SuggestedFilename);
  }

  internal async Task<string?> ConfirmAsync(CancellationToken cancellation) {
    try {
      return await confirmed.Task.WaitAsync(TimeSpan.FromSeconds(3), cancellation).ConfigureAwait(false);
    } catch (TimeoutException) {
      return null;
    }
  }
}
