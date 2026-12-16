using Urd.Core.Sessions;
using Xunit;

namespace Urd.Backend.Tests.Sessions;

public sealed class SessionStatusSubagentViewTests {
  [Fact]
  public void AppliesLiveFencesAndDropsAnUnownedWorkingAnchor() {
    var startedAt = new DateTimeOffset(2026, 12, 16, 1, 2, 3, TimeSpan.Zero);
    var contextUsage = new SessionContextUsage(900, SessionContextUsageSource.LastMeasured);
    var stored = new SubagentView(4, true, "child", Guid.NewGuid(), "model", null, 4096,
        contextUsage, new SessionWorkingTime(23, startedAt), AdmissionFenced: true);
    var status = new SessionStatus(4);

    SubagentView live = status.WithLiveSubagentView(stored, Guid.NewGuid(), stopRequested: false,
        acceptingUserMessages: true, execution: null);

    Assert.True(live.AdmissionFenced);
    Assert.Equal(23, live.WorkingTime!.CompletedMilliseconds);
    Assert.Null(live.WorkingTime.StartedAt);
    Assert.Equal(contextUsage, live.ContextUsage);
    Assert.True(status.WithLiveSubagentView(stored with { HistoryRevision = 5 }, unsettledExecutionId: null,
        stopRequested: false, acceptingUserMessages: true, execution: null).AdmissionFenced);
    Assert.True(status.WithLiveSubagentView(stored, unsettledExecutionId: null, stopRequested: false,
        acceptingUserMessages: false, execution: null).AdmissionFenced);
  }

  [Fact]
  public void LeavesAnIdleViewAvailableWhenHistoryAndAdmissionAreCurrent() {
    var contextUsage = new SessionContextUsage(900, SessionContextUsageSource.Measured);
    var stored = new SubagentView(4, true, "child", Guid.NewGuid(), "model", null, 4096,
        contextUsage, new SessionWorkingTime(23, null), AdmissionFenced: true);
    var status = new SessionStatus(4);

    SubagentView live = status.WithLiveSubagentView(stored, unsettledExecutionId: null, stopRequested: false,
        acceptingUserMessages: true, execution: null);

    Assert.False(live.AdmissionFenced);
    Assert.Equal(contextUsage, live.ContextUsage);
  }
}
