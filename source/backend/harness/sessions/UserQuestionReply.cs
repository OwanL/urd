namespace Urd.Core.Sessions;

// Coordinates the published human wait with the single answer or cancellation that ends it.
internal sealed class UserQuestionReply {
  private readonly Lock gate = new();
  private readonly TaskCompletionSource<string> reply = new(TaskCreationOptions.RunContinuationsAsynchronously);
  private Action<bool>? setWaiting;

  internal Task<string> Task => reply.Task;

  internal void Publish(Action<bool>? observeWait) {
    lock (gate) {
      if (!Task.IsCompleted) {
        setWaiting = observeWait;
        setWaiting?.Invoke(true);
      }
    }
  }

  internal bool TryAnswer(string answer) {
    lock (gate) {
      EndWait();
      return reply.TrySetResult(answer);
    }
  }

  internal void Cancel(CancellationToken cancellation) {
    lock (gate) {
      EndWait();
      reply.TrySetCanceled(cancellation);
    }
  }

  private void EndWait() {
    setWaiting?.Invoke(false);
    setWaiting = null;
  }
}
