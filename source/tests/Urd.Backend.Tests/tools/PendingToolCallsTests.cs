using System.Text.Json;
using Urd.Backend.Tests.Support;
using Urd.Core.Execution;
using Urd.Core.Tools;
using Xunit;
using static Urd.Backend.Tests.Support.TestAsync;

namespace Urd.Backend.Tests.Tools;

public sealed class PendingToolCallsTests {
  [Fact]
  public async Task CancellationAndJoinAreScopedToExecution() {
    var pending = new PendingToolCalls();
    Guid first = Guid.NewGuid(), second = Guid.NewGuid();
    var firstDone = Signal();
    var secondDone = Signal();
    var firstSource = new CancellationTokenSource();
    var secondSource = new CancellationTokenSource();
    Guid firstRequest = Guid.NewGuid();
    pending.Add(first, firstRequest, Call("first", "work"), firstDone.Task, firstSource);
    pending.Add(second, Guid.NewGuid(), Call("second", "other"), secondDone.Task, secondSource);
    Task join = pending.JoinExecutionAsync(first);
    try {
      Assert.Equal("work", Assert.Single(pending.ReadActivity(first)!.Names));
      pending.MarkInvocationFinished(firstRequest, "first");
      Assert.Null(pending.ReadActivity(first));
      Assert.Equal("other", Assert.Single(pending.ReadActivity(second)!.Names));
      pending.RequestCancelExecution(first);
      Assert.True(firstSource.IsCancellationRequested);
      Assert.False(secondSource.IsCancellationRequested);
      Assert.False(join.IsCompleted);
      firstDone.SetResult();
      await join.WaitAsync(TestTimeout);
      Assert.Equal("second", Assert.Single(pending.List()).CallId);
    } finally {
      firstDone.TrySetResult();
      secondDone.TrySetResult();
      await Task.WhenAll(join, pending.JoinExecutionAsync(second)).WaitAsync(TestTimeout);
    }
  }

  [Fact]
  public async Task BackgroundCancelControlExcludesOnlyItsOwnIdentityAndAcknowledgesWithoutJoining() {
    var pending = new PendingToolCalls();
    Guid execution = Guid.NewGuid(), request = Guid.NewGuid();
    var done = Signal();
    var caller = new CancellationTokenSource();
    var sibling = new CancellationTokenSource();
    var otherRequest = new CancellationTokenSource();
    pending.Add(execution, request, Call("cancel", "cancel_pending_calls"), done.Task, caller);
    pending.Add(execution, request, Call("sibling"), done.Task, sibling);
    pending.Add(execution, Guid.NewGuid(), Call("cancel"), done.Task, otherRequest);
    var context = new ToolContext(".", request, "cancel", false, _ => { });
    var cancel = new CancelPendingCallsTool(pending);
    var list = new ListPendingCallsTool(pending);
    try {
      ToolOutput output = await cancel.RunAsync(Arguments, context, CancellationToken.None).WaitAsync(TestTimeout);
      Assert.Equal(2, output.Details!.Value.GetProperty("cancellationRequested").GetInt32());
      Assert.Contains("background tool call", output.Text, StringComparison.Ordinal);
      Assert.False(caller.IsCancellationRequested);
      Assert.True(sibling.IsCancellationRequested);
      Assert.True(otherRequest.IsCancellationRequested);
      Assert.Equal(0, pending.RequestCancelOthers(request, "cancel"));
      Assert.False(done.Task.IsCompleted);
      ToolOutput snapshot = await list.RunAsync(Arguments, context, CancellationToken.None);
      Assert.Equal(3, snapshot.Details!.Value.GetArrayLength());
      Assert.Equal(2, pending.List().Count(call => call.CancellationRequested));
      Assert.Equal("list_pending_calls", list.Name);
      Assert.Equal("cancel_pending_calls", cancel.Name);
      Assert.All(new AgentTool[] { list, cancel }, tool => {
        Assert.Contains("background tool calls", tool.Description, StringComparison.Ordinal);
        Assert.Equal("object", tool.ParametersSchema.GetProperty("type").GetString());
        Assert.Empty(tool.ParametersSchema.GetProperty("properties").EnumerateObject());
      });
    } finally {
      done.TrySetResult();
      await pending.JoinExecutionAsync(execution).WaitAsync(TestTimeout);
    }
  }

  [Fact]
  public async Task QuickUnchangedPollsReturnOnlyTheWaitInstructionUntilAMinutePasses() {
    var pending = new PendingToolCalls();
    var clock = new ManualProviderClock();
    var list = new ListPendingCallsTool(pending, clock);
    var context = new ToolContext(".", Guid.NewGuid(), "check", false, _ => { });
    Guid execution = Guid.NewGuid();
    var done = Signal();
    pending.Add(execution, context.RequestId, Call("work"), done.Task, new CancellationTokenSource());
    try {
      ToolOutput first = await list.RunAsync(Arguments, context, CancellationToken.None);
      Assert.Equal(first.Details!.Value.GetRawText(), first.Text);

      clock.Advance(TimeSpan.FromSeconds(59));
      ToolOutput repeated = await list.RunAsync(Arguments, context, CancellationToken.None);
      Assert.Null(repeated.Details);
      Assert.DoesNotContain(first.Text, repeated.Text, StringComparison.Ordinal);
      Assert.Contains("one short sentence naming what you're waiting for", repeated.Text, StringComparison.Ordinal);
      Assert.Contains("Don't call another tool or give a final report", repeated.Text, StringComparison.Ordinal);

      var otherAgentList = new ListPendingCallsTool(pending, clock);
      Assert.Equal(first.Text, (await otherAgentList.RunAsync(Arguments, context, CancellationToken.None)).Text);

      clock.Advance(TimeSpan.FromSeconds(8));
      ToolOutput again = await list.RunAsync(Arguments, context, CancellationToken.None);
      Assert.Equal(repeated.Text, again.Text);

      clock.Advance(TimeSpan.FromMinutes(1));
      Assert.Equal(first.Text, (await list.RunAsync(Arguments, context, CancellationToken.None)).Text);
    } finally {
      done.TrySetResult();
      await pending.JoinExecutionAsync(execution).WaitAsync(TestTimeout);
    }
  }

  [Fact]
  public async Task PendingWorkChangesSuppressNudgesAndBackgroundStatusChecksDoNotCountAsWork() {
    var pending = new PendingToolCalls();
    var list = new ListPendingCallsTool(pending, new ManualProviderClock());
    var context = new ToolContext(".", Guid.NewGuid(), "check", false, _ => { });
    Guid workExecution = Guid.NewGuid(), checkExecution = Guid.NewGuid();
    var workDone = Signal();
    var checkDone = Signal();
    pending.Add(workExecution, context.RequestId, Call("work"), workDone.Task, new CancellationTokenSource());
    try {
      await list.RunAsync(Arguments, context, CancellationToken.None);
      pending.RequestCancelExecution(workExecution);
      ToolOutput changed = await list.RunAsync(Arguments, context, CancellationToken.None);
      Assert.Equal(changed.Details!.Value.GetRawText(), changed.Text);
      Assert.True(changed.Details.Value[0].GetProperty("cancellationRequested").GetBoolean());

      pending.Add(checkExecution, context.RequestId, Call(context.CallId, list.Name), checkDone.Task, new CancellationTokenSource());
      ToolOutput backgroundCheck = await list.RunAsync(Arguments, context, CancellationToken.None);
      Assert.Null(backgroundCheck.Details);
      Assert.Contains("unchanged", backgroundCheck.Text, StringComparison.Ordinal);

      workDone.SetResult();
      await pending.JoinExecutionAsync(workExecution).WaitAsync(TestTimeout);
      await list.RunAsync(Arguments, context, CancellationToken.None);
      ToolOutput checksOnly = await list.RunAsync(Arguments, context, CancellationToken.None);
      Assert.Equal(context.CallId, checksOnly.Details!.Value[0].GetProperty("callId").GetString());
      Assert.Equal(checksOnly.Details.Value.GetRawText(), checksOnly.Text);
    } finally {
      workDone.TrySetResult();
      checkDone.TrySetResult();
      await Task.WhenAll(pending.JoinExecutionAsync(workExecution), pending.JoinExecutionAsync(checkExecution)).WaitAsync(TestTimeout);
    }
  }

  private static JsonElement Arguments => JsonSerializer.SerializeToElement(new { });
  private static LlmToolCall Call(string id, string name = "test") => new(id, name, Arguments);
}
