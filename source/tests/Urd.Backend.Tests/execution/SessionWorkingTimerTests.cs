using Urd.Backend.Tests.Support;
using Urd.Core.Execution;
using Urd.Core.Providers;
using Urd.Core.Sessions;
using Xunit;

namespace Urd.Backend.Tests.Execution;

public sealed class SessionWorkingTimerTests {
  [Fact]
  public void SnapshotHintsAdvanceOnlyTheWatchedStateVersion() {
    Guid session = Guid.NewGuid();
    var notifications = new SessionNotifications(session);
    var watched = new List<SessionChange>();
    var tab = new List<SessionChange>();
    using IDisposable watchedSubscription = notifications.Subscribe(watched.Add, true, "running", null, false, []);
    using IDisposable tabSubscription = notifications.Subscribe(tab.Add, false, "running", null, false, []);
    notifications.Publish("running", null, false, questionsChanged: true, null, transcriptRemoved: true, []);
    var appended = new TranscriptTailExtent(Guid.NewGuid(), Guid.NewGuid(), 0, 2, 40);
    notifications.Publish("running", null, false, questionsChanged: false, appended, transcriptRemoved: false, []);
    SessionChange prior = watched[^1];
    Assert.Equal(appended, prior.TailExtent);
    Assert.Equal(1, prior.SnapshotVersion);
    Assert.Equal(1, prior.StructureVersion);

    Assert.Equal(new long[] { 0, 1 }, tab.Select(change => change.QuestionsVersion));
    SessionChange[] tabBeforeHint = [.. tab];
    notifications.PublishSnapshotHint();

    Assert.Equal(tabBeforeHint, tab);
    SessionChange hint = watched[^1];
    Assert.Equal(prior with { Version = prior.Version + 1, SnapshotVersion = prior.Version + 1 }, hint);
    notifications.Publish("running", null, false, questionsChanged: false, appended, transcriptRemoved: false, []);
    Assert.Equal(hint.SnapshotVersion, watched[^1].SnapshotVersion);
    Assert.Equal(hint.StructureVersion, watched[^1].StructureVersion);
    var replay = new List<SessionChange>();
    using IDisposable replaySubscription = notifications.Subscribe(replay.Add, true, "running", null, false, []);
    Assert.Equal(hint.SnapshotVersion, replay[^1].SnapshotVersion);
    Assert.Equal(hint.StructureVersion, replay[^1].StructureVersion);

    notifications.Publish("running", null, false, questionsChanged: false, null, transcriptRemoved: false, []);
    notifications.PublishSnapshotHint();
    Assert.Null(watched[^1].TailExtent);
  }

  [Fact]
  public void ClosedModelAndQueueIntervalsAreMonotonicAndAddToTheAggregate() {
    var clock = new ManualProviderClock();
    var timer = new SessionWorkingTimer(clock);
    timer.Start();
    clock.Advance(TimeSpan.FromMilliseconds(10.5));
    timer.SetModelPhase(ModelWorkingPhase.WaitingForResponse);
    clock.Advance(TimeSpan.FromMilliseconds(19.5));
    clock.MoveWallTime(TimeSpan.FromDays(-1));
    timer.ObserveModelPhase(ModelWorkingPhase.Reasoning);
    SessionWorkingTime live = timer.Overlay(new(40, null, HasUnknownDuration: true));
    Assert.Equal(70, live.CompletedMilliseconds);
    Assert.True(live.HasUnknownDuration);
    Assert.Equal(live.StartedAt, live.Breakdown!.Active?.StartedAt);
    Assert.Equal("reasoning", live.Breakdown.Active?.Kind);
    Assert.Contains(new(SessionWorkingTimeCategory.Unattributed, null, null, 40), live.Breakdown.Completed);

    clock.Advance(TimeSpan.FromMilliseconds(30));
    timer.SetProviderWait(ProviderWaitReason.RetryDelay);
    clock.Advance(TimeSpan.FromMilliseconds(40));
    timer.SetProviderWait(ProviderWaitReason.ManualPause);
    Assert.Null(timer.Overlay(null).StartedAt);
    clock.Advance(TimeSpan.FromHours(1));
    timer.SetProviderWait(null);
    timer.ObserveModelPhase(ModelWorkingPhase.Generation);
    clock.Advance(TimeSpan.FromMilliseconds(50));
    timer.ObserveModelPhase(ModelWorkingPhase.Unclassified);
    clock.Advance(TimeSpan.FromMilliseconds(60));
    WorkingTimeCheckpoint checkpoint = timer.Finish();
    Assert.Equal(210, checkpoint.Milliseconds);
    Assert.Equal(210, checkpoint.Buckets.Sum(bucket => bucket.Milliseconds));
    Assert.Contains(new(SessionWorkingTimeCategory.Other, null, null, 10), checkpoint.Buckets);
    Assert.Contains(new(SessionWorkingTimeCategory.Model, "waitingForResponse", null, 20), checkpoint.Buckets);
    Assert.Contains(new(SessionWorkingTimeCategory.Model, "reasoning", null, 30), checkpoint.Buckets);
    Assert.Contains(new(SessionWorkingTimeCategory.RetryWait, "retryDelay", null, 40), checkpoint.Buckets);
    Assert.Contains(new(SessionWorkingTimeCategory.Model, "generation", null, 50), checkpoint.Buckets);
    Assert.Contains(new(SessionWorkingTimeCategory.Model, "toolCallsAndData", null, 60), checkpoint.Buckets);
    clock.Advance(TimeSpan.FromHours(1));
    Assert.Equal(210, timer.Finish().Milliseconds);
  }

  [Fact]
  public void ABackgroundQuestionOnlyStopsItsOwnContributionWhileTheDriverIsParked() {
    var clock = new ManualProviderClock();
    var timer = new SessionWorkingTimer(clock);
    Guid request = Guid.NewGuid();
    timer.Start();
    timer.StartBackground(request, "ask", "ask_user");
    timer.SetUserWait(request, "ask", waiting: true);
    timer.StartBackground(request, "sibling", "bash");
    timer.Park(waitsForBackground: true);
    clock.Advance(TimeSpan.FromMilliseconds(10));
    timer.FinishBackground(request, "sibling");
    Assert.True(timer.HasBackgroundTools);
    Assert.Null(timer.Overlay(null).StartedAt);
    clock.Advance(TimeSpan.FromHours(1));
    timer.SetUserWait(request, "ask", waiting: false);
    Assert.Equal("ask_user", timer.Overlay(null).Breakdown?.Active?.Kind);
    clock.Advance(TimeSpan.FromMilliseconds(20));
    timer.FinishBackground(request, "ask");
    Assert.Null(timer.Overlay(null).StartedAt);
    WorkingTimeCheckpoint checkpoint = timer.Finish();
    Assert.Equal(30, checkpoint.Milliseconds);
    Assert.Equal<SessionWorkingTimeBucket>([
      new(SessionWorkingTimeCategory.BackgroundWait, "bash", null, 10),
      new(SessionWorkingTimeCategory.BackgroundWait, "ask_user", null, 20)
    ], checkpoint.Buckets);
  }

  [Fact]
  public void CountsOverlappingSiblingsOnceAndExcludesOnlyTheSuspendedCall() {
    var clock = new ManualProviderClock();
    var timer = new SessionWorkingTimer(clock);
    Guid request = Guid.NewGuid();
    timer.Start();
    timer.StartBackground(request, "one", "bash");
    timer.StartBackground(request, "two", "bash");
    timer.StartForeground(request, "ask", "ask_user");
    timer.StartForeground(request, "child", "subagent");
    clock.Advance(TimeSpan.FromMilliseconds(10));
    timer.SetUserWait(request, "ask", waiting: true);
    clock.Advance(TimeSpan.FromMilliseconds(20));
    timer.FinishForeground(request, "child");
    Assert.Null(timer.Overlay(null).StartedAt);
    clock.Advance(TimeSpan.FromMinutes(1));
    timer.SetUserWait(request, "ask", waiting: false);
    clock.Advance(TimeSpan.FromMilliseconds(30));
    timer.FinishForeground(request, "ask");
    timer.Park(waitsForBackground: true);
    clock.Advance(TimeSpan.FromMilliseconds(40));
    timer.FinishBackground(request, "one");
    clock.Advance(TimeSpan.FromMilliseconds(50));
    timer.Wake();
    timer.FinishBackground(request, "two");
    timer.Park(waitsForBackground: false);
    clock.Advance(TimeSpan.FromMinutes(1));

    WorkingTimeCheckpoint checkpoint = timer.Finish();
    Assert.Equal(150, checkpoint.Milliseconds);
    Assert.Equal(150, checkpoint.Buckets.Sum(bucket => bucket.Milliseconds));
    Assert.Contains(new(SessionWorkingTimeCategory.Tools, null, true, 10), checkpoint.Buckets);
    Assert.Contains(new(SessionWorkingTimeCategory.Tools, "subagent", null, 20), checkpoint.Buckets);
    Assert.Contains(new(SessionWorkingTimeCategory.Tools, "ask_user", null, 30), checkpoint.Buckets);
    Assert.Contains(new(SessionWorkingTimeCategory.BackgroundWait, null, true, 40), checkpoint.Buckets);
    Assert.Contains(new(SessionWorkingTimeCategory.BackgroundWait, "bash", null, 50), checkpoint.Buckets);
  }
}
