namespace Urd.Core.Providers;

// One session's recovery state; no live transport survives the execution that opened it.
internal sealed class ModelConversation {
  private ChatGptSocketFallback? fallback;

  internal ChatGptSocketRun? OpenTransport(LlmSelection selection) =>
      selection.Connection.Route == ProviderRoute.ChatGpt
          ? new ChatGptSocketRun(fallback: fallback ??= new()) : null;
}
