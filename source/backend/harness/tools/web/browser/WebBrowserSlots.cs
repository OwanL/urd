namespace Urd.Core.Tools;

internal sealed class WebBrowserSlots(Func<long?> availableBytes) {
  private const long ExtraPageThreshold = 500L * 1024 * 1024;
  private readonly Lock sync = new();
  private readonly LinkedList<TaskCompletionSource<Slot>> waiting = new();
  private int active;
  private int opening;

  public async Task<Slot> AcquireAsync(TimeSpan timeout, CancellationToken cancellation) {
    cancellation.ThrowIfCancellationRequested();
    var ready = new TaskCompletionSource<Slot>(TaskCreationOptions.RunContinuationsAsynchronously);
    LinkedListNode<TaskCompletionSource<Slot>> request;
    lock (sync) {
      request = waiting.AddLast(ready);
      AdmitNext();
    }
    if (ready.Task.IsCompleted)
      return await ready.Task;

    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
    deadline.CancelAfter(timeout);
    using var registration = deadline.Token.Register(() => {
      lock (sync) {
        if (request.List is null)
          return;
        waiting.Remove(request);
        if (cancellation.IsCancellationRequested)
          ready.SetCanceled(cancellation);
        else
          ready.SetException(WebTimeoutException.SlotQueue());
      }
    });
    return await ready.Task;
  }

  private void AdmitNext() {
    if (waiting.First is not { } next || active >= 12)
      return;
    // Wait for Chromium to create the previous pages before sampling RAM for another one.
    if (active >= 2 && (opening != 0 || availableBytes() is not >= ExtraPageThreshold))
      return;
    waiting.RemoveFirst();
    active++;
    opening++;
    next.Value.SetResult(new Slot(this));
  }

  internal sealed class Slot(WebBrowserSlots owner) : IDisposable {
    private bool opened;

    public void PageOpened() {
      lock (owner.sync) {
        opened = true;
        owner.opening--;
        owner.AdmitNext();
      }
    }

    public void Dispose() {
      lock (owner.sync) {
        if (!opened)
          owner.opening--;
        owner.active--;
        owner.AdmitNext();
      }
    }
  }
}
