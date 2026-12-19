namespace Urd.Core.Providers;

// One session's recovery state; no live transport survives the execution that opened it.
internal sealed class ModelConversation {
  internal const string SessionIdProperty = "urd.conversation.session-id";

  private ResponsesSocketFallback? fallback;

  internal ResponsesSocketRun? OpenTransport(LlmSelection selection) =>
      selection.Connection.SupportsResponsesSocket
          ? new ResponsesSocketRun(fallback: fallback ??= new()) : null;
}
