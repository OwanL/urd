using System.Text.Json;
using System.Text.Json.Serialization;
using Urd.Core.Context;

namespace Urd.Core.Tools;

internal sealed class ListPendingCallsTool(PendingToolCalls pending) : AgentTool {
  private readonly Lock pollGate = new();
  private PendingToolCall[] lastPendingWork = [];
  private long lastPollAt;

  internal override bool RequiresWorkingDirectory => false;
  internal override BackgroundOption BackgroundOption => BackgroundOption.Ignored;

  public override string Name => "list_pending_calls";
  public override ToolRelevance RelevantWhen => ToolRelevance.Always;
  public override string Description => """
    List pending background tool calls in this session by ID and elapsed seconds. Only requested cancellations are flagged.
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
    TimeProvider clock = pending.Clock;
    IReadOnlyList<PendingToolCall> snapshot;
    long now;
    bool unchangedPoll;
    lock (pollGate) {
      snapshot = pending.List();
      now = clock.GetTimestamp();
      // Background status checks can appear in the listing, but aren't work to wait for.
      PendingToolCall[] work = snapshot.Where(call => call.Name != Name).ToArray();
      unchangedPoll = work.Length > 0 && work.AsSpan().SequenceEqual(lastPendingWork)
          && clock.GetElapsedTime(lastPollAt, now) < TimeSpan.FromMinutes(1);
      lastPollAt = now;
      lastPendingWork = work;
    }

    if (unchangedPoll)
      return Task.FromResult(new ToolOutput("Pending background work is unchanged. Do not poll. " +
          SharedAgentGuidance.BackgroundWait, []));

    JsonElement calls = JsonSerializer.SerializeToElement(snapshot.Select(call => new PendingCall(
        call.Background.Id, (long)clock.GetElapsedTime(call.StartedAt, now).TotalSeconds, call.CancellationRequested)),
        JsonSerializerOptions.Web);
    return Task.FromResult(new ToolOutput(calls.GetRawText(), [], calls));
  }

  private readonly record struct PendingCall(string Id, long ElapsedSeconds,
      [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool CancellationRequested);
}
