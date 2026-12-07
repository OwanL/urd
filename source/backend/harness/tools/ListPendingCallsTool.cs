using System.Text.Json;

namespace Urd.Core.Tools;

internal sealed class ListPendingCallsTool(PendingToolCalls pending, TimeProvider? timeProvider = null) : AgentTool {
  private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
  private readonly Lock pollGate = new();
  private PendingToolCall[] lastPendingWork = [];
  private long lastPollAt;

  internal override bool RequiresWorkingDirectory => false;

  public override string Name => "list_pending_calls";
  public override ToolRelevance RelevantWhen => ToolRelevance.Always;
  public override string Description => """
    List pending tool calls, including their identities, start times and cancellation-request status.
    Use only when knowing what is pending affects your next action and you cannot tell from the calls and results already in context.
    Do not poll for results. If there is no other work to do, end your reply without a final summary; Urd resumes you when a result arrives.
    """;
  public override JsonElement ParametersSchema { get; } = ToolSchema.Parse("""
    {
      "type": "object",
      "properties": {},
      "additionalProperties": false
    }
    """);

  public override Task<ToolOutput> RunAsync(JsonElement arguments, ToolContext context, CancellationToken cancellation) {
    IReadOnlyList<PendingToolCall> snapshot;
    TimeSpan? repeatedAfter = null;
    lock (pollGate) {
      snapshot = pending.List();
      long now = clock.GetTimestamp();
      // Background status checks can appear in the listing, but aren't work to wait for.
      PendingToolCall[] work = snapshot.Where(call => call.Name != Name).ToArray();
      if (work.Length > 0 && work.AsSpan().SequenceEqual(lastPendingWork)) {
        TimeSpan elapsed = clock.GetElapsedTime(lastPollAt, now);
        if (elapsed < TimeSpan.FromMinutes(1))
          repeatedAfter = elapsed;
      }
      lastPollAt = now;
      lastPendingWork = work;
    }

    JsonElement calls = JsonSerializer.SerializeToElement(snapshot, JsonSerializerOptions.Web);
    string text = calls.GetRawText();
    if (repeatedAfter is { } sinceLastPoll) {
      string delay = sinceLastPoll.Seconds switch {
        0 => "less than a second",
        1 => "1 second",
        int seconds => $"{seconds} seconds"
      };
      text += $"\n\nYou last checked {delay} ago, and the pending work hasn't changed. Do not keep polling. " +
        "If you're only waiting for a tool result, end your turn with a short status message. Urd will resume you when a result arrives.";
    }
    return Task.FromResult(new ToolOutput(text, [], calls));
  }
}
