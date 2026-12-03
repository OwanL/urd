using System.Text.Json;
using System.Threading.Channels;
using Urd.Backend.Tests.Support;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Urd.Core.Usage;
using Urd.Server;
using Xunit;
using static Urd.Backend.Tests.Support.TestAsync;

namespace Urd.Backend.Tests.Hosting;

public sealed class SessionMetricsPublisherTests {
  [Fact]
  public async Task PagesShareOneReaderAndCommitsRacingTheSeedCoalesceToOneTrailingRead() {
    using var database = new TemporaryDatabase();
    using UrdStore store = UrdStore.Open(database.Path);
    var providerWaiting = Signal();
    var providerRelease = Signal();
    using var client = new ScriptedChatClient(token => ScriptedResponses.Paused(providerWaiting, providerRelease, token));
    await using var sessions = new SessionManager(store, _ => client, [], Path.GetDirectoryName(database.Path)!);
    PrimarySession session = await sessions.CreatePrimaryAsync();
    Guid[] open = [session.Id];
    using var deadline = new CancellationTokenSource(TestTimeout);
    CancellationToken cancellation = deadline.Token;
    var firstRead = Signal();
    var snapshotRefreshed = Signal();
    using var releaseRead = new ManualResetEventSlim();
    int seedReads = 0;
    int snapshotReads = 0;
    int usageReads = 0;
    await using var metrics = new SessionMetricsPublisher(ReadSeed, store.Usage.ReadLifetimeTotals, ReadMetricsAsync, id => {
      Interlocked.Increment(ref usageReads);
      return store.ReadUsage(id, detail: false);
    }, (_, failure) => Assert.Fail(failure.Message));
    store.Usage.Changed += metrics.InvalidateUsage;
    using var hub = new SessionEventHub(sessions, metrics);
    Assert.True(hub.TryCreate(out SessionEventPage first));
    using var firstPage = first;
    Assert.True(hub.TryCreate(out SessionEventPage second));
    using var secondPage = second;
    UserMessageReceipt receipt = await session.SubmitUserMessageAsync(new(Guid.NewGuid(), 0, "test", TestLlmSelection.Default));
    try {
      await providerWaiting.Task.WaitAsync(cancellation);
      await firstPage.UpdateAsync(sessions, open, [], cancellation, metrics: open);
      await firstRead.Task.WaitAsync(cancellation);
      await secondPage.UpdateAsync(sessions, open, [], cancellation, metrics: open);

      await session.ReadUnderLockAsync(() => {
        for (int index = 0; index < 64; index++)
          session.PublishSnapshotHint();
        return true;
      }, cancellation);
      releaseRead.Set();
      await snapshotRefreshed.Task.WaitAsync(cancellation);

      JsonElement firstPush = await ReadMetricsEventAsync(firstPage, cancellation);
      JsonElement secondPush = await ReadMetricsEventAsync(secondPage, cancellation);
      Assert.True(JsonElement.DeepEquals(firstPush, secondPush));
      SessionSnapshot snapshot = await session.ReadSnapshotAsync(cancellation);
      Assert.Equal(snapshot.WorkingTime!.StartedAt,
          firstPush.GetProperty("Metrics").GetProperty("WorkingTime").GetProperty("StartedAt").GetDateTimeOffset());
      Assert.Equal(1, Volatile.Read(ref seedReads));
      Assert.Equal(1, Volatile.Read(ref snapshotReads));
      Assert.Equal(0, Volatile.Read(ref usageReads));

      Guid child = Guid.NewGuid();
      store.Sessions.CreateSubagent(child, session.Id, "helper");
      var charge = new UsageRequest(Guid.NewGuid(), child, "provider", "model", "conversation", DateTimeOffset.UtcNow,
          null, 1.23m, true, null, null, null, TestLlmSelection.Default.Connection.Id, receipt.ExecutionId);
      store.Usage.Begin(charge);
      JsonElement chargedFirst = await ReadMetricsEventAsync(firstPage, cancellation);
      JsonElement chargedSecond = await ReadMetricsEventAsync(secondPage, cancellation);
      Assert.True(JsonElement.DeepEquals(chargedFirst, chargedSecond));
      JsonElement totals = chargedFirst.GetProperty("Usage").GetProperty("Totals");
      Assert.Equal(1.23m, totals.GetProperty("CostUsd").GetDecimal());
      Assert.Equal(1, totals.GetProperty("ActiveRequests").GetInt32());
      Assert.Equal(1, Volatile.Read(ref usageReads));

      // Removing both interests drops the shared cached values and does not schedule more reads.
      await firstPage.UpdateAsync(sessions, open, [], cancellation);
      await secondPage.UpdateAsync(sessions, open, [], cancellation);
      store.Usage.Update(charge with { FinishedAt = DateTimeOffset.UtcNow, CostUsd = 1.5m, IsEstimate = false });
      await firstPage.UpdateAsync(sessions, open, [], cancellation, metrics: open);
      JsonElement resubscribed = await ReadMetricsEventAsync(firstPage, cancellation);
      Assert.Equal(1.5m, resubscribed.GetProperty("Usage").GetProperty("Totals").GetProperty("CostUsd").GetDecimal());
      Assert.Equal(2, Volatile.Read(ref seedReads));
      Assert.Equal(1, Volatile.Read(ref usageReads));
    } finally {
      store.Usage.Changed -= metrics.InvalidateUsage;
      releaseRead.Set();
      providerRelease.TrySetResult();
    }

    IReadOnlyDictionary<Guid, StoredSessionMetrics> ReadSeed(IReadOnlyList<Guid> ids) {
      var snapshots = store.Snapshots.ReadMetricsBatch(ids);
      if (Interlocked.Increment(ref seedReads) == 1) {
        firstRead.TrySetResult();
        releaseRead.Wait(cancellation);
      }
      return snapshots;
    }

    async Task<SessionMetrics> ReadMetricsAsync(PrimarySession target, CancellationToken token) {
      Interlocked.Increment(ref snapshotReads);
      SessionMetrics snapshot = await target.ReadMetricsAsync(token);
      snapshotRefreshed.TrySetResult();
      return snapshot;
    }
  }

  [Fact]
  public async Task RegistrationBatchesBothInitialReadsAfterStatusWithoutWaitingForCoalescing() {
    using var database = new TemporaryDatabase();
    using UrdStore store = UrdStore.Open(database.Path);
    var waitingFirst = Signal();
    var waitingSecond = Signal();
    var providerRelease = Signal();
    using var client = new ScriptedChatClient((request, token) => ScriptedResponses.Paused(
        request.LastUserText == "first" ? waitingFirst : waitingSecond, providerRelease, token));
    using var tolerant = new PrepassTolerantChatClient(client, disposeInner: false);
    await using var sessions = new SessionManager(store, _ => tolerant);
    PrimarySession first = await sessions.CreatePrimaryAsync();
    PrimarySession idle = await sessions.CreatePrimaryAsync();
    PrimarySession second = await sessions.CreatePrimaryAsync();
    Guid[] open = [first.Id, idle.Id, second.Id];
    Guid[] qualifying = [first.Id, second.Id];
    using var deadline = new CancellationTokenSource(TestTimeout);
    CancellationToken cancellation = deadline.Token;
    var clock = new ManualProviderClock();
    var seedInProgress = Signal();
    var usageSeedInProgress = Signal();
    using var releaseSeed = new ManualResetEventSlim();
    using var releaseUsageSeed = new ManualResetEventSlim();
    int seedSnapshotReads = 0;
    int seedUsageReads = 0;
    int snapshotRefreshReads = 0;
    int usageRefreshReads = 0;
    await using var publisher = new SessionMetricsPublisher(ids => {
      Interlocked.Increment(ref seedSnapshotReads);
      Assert.Equal(qualifying, ids);
      var metrics = store.Snapshots.ReadMetricsBatch(ids);
      seedInProgress.TrySetResult();
      releaseSeed.Wait(cancellation);
      return metrics;
    }, ids => {
      Interlocked.Increment(ref seedUsageReads);
      Assert.Equal(qualifying, ids);
      var totals = store.Usage.ReadLifetimeTotals(ids);
      usageSeedInProgress.TrySetResult();
      releaseUsageSeed.Wait(cancellation);
      return totals;
    }, (target, token) => {
      Interlocked.Increment(ref snapshotRefreshReads);
      return target.ReadMetricsAsync(token);
    }, id => {
      Interlocked.Increment(ref usageRefreshReads);
      return store.ReadUsage(id, detail: false);
    }, (_, failure) => Assert.Fail(failure.Message), clock);
    using var hub = new SessionEventHub(sessions, publisher);
    Assert.True(hub.TryCreate(out SessionEventPage page));
    using (page) {
      try {
        UserMessageReceipt receipt = await first.SubmitUserMessageAsync(new(Guid.NewGuid(), 0, "first", TestLlmSelection.Default));
        await waitingFirst.Task.WaitAsync(cancellation);
        await second.SubmitUserMessageAsync(new(Guid.NewGuid(), 0, "second", TestLlmSelection.Default));
        await waitingSecond.Task.WaitAsync(cancellation);
        var charge = new UsageRequest(Guid.NewGuid(), first.Id, "provider", "model", "conversation", DateTimeOffset.UtcNow,
            null, 1.23m, true, null, null, null, TestLlmSelection.Default.Connection.Id, receipt.ExecutionId);
        store.Usage.Begin(charge);

        // Deliberately do not advance the clock. Registration cannot wait for an update debounce.
        await page.UpdateAsync(sessions, open, [], cancellation, metrics: open);
        await seedInProgress.Task.WaitAsync(cancellation);
        var statuses = new Dictionary<Guid, string>();
        while (statuses.Count != open.Length) {
          SessionSseEvent message = Assert.IsType<SessionSseEvent>((await page.ReadNextAsync(cancellation)).Event);
          Assert.NotEqual("session-metrics", message.Name);
          if (message.Name == "status")
            statuses.Add(message.Session!.Value, JsonSerializer.SerializeToElement(message.Data).GetProperty("status").GetString()!);
        }
        Assert.Equal("running", statuses[first.Id]);
        Assert.Equal("idle", statuses[idle.Id]);
        Assert.Equal("running", statuses[second.Id]);
        releaseSeed.Set();

        await usageSeedInProgress.Task.WaitAsync(cancellation);
        store.Usage.Update(charge with { FinishedAt = DateTimeOffset.UtcNow, CostUsd = 1.50m });
        publisher.InvalidateUsage(first.Id);
        releaseUsageSeed.Set();

        var pushes = new Dictionary<Guid, JsonElement>();
        for (int index = 0; index < qualifying.Length; index++) {
          JsonElement push = await ReadMetricsEventAsync(page, cancellation);
          pushes.Add(push.GetProperty("session").GetGuid(), push);
          Assert.Equal(JsonValueKind.Object, push.GetProperty("Metrics").GetProperty("WorkingTime").ValueKind);
          Assert.True(push.GetProperty("Usage").GetProperty("TotalsComplete").GetBoolean());
        }
        Assert.Equal(1.23m, Cost(pushes[first.Id]));
        Assert.Equal(0m, Cost(pushes[second.Id]));
        Assert.Equal(1, Volatile.Read(ref seedSnapshotReads));
        Assert.Equal(1, Volatile.Read(ref seedUsageReads));
        Assert.Equal(0, Volatile.Read(ref snapshotRefreshReads));
        Assert.Equal(0, Volatile.Read(ref usageRefreshReads));

        TimeSpan delay = await clock.NextDelayAsync();
        Assert.Equal(TimeSpan.FromMilliseconds(75), delay);
        Assert.Equal(0, Volatile.Read(ref usageRefreshReads));
        clock.Advance(delay);
        Assert.Equal(1.50m, Cost(await ReadMetricsEventAsync(page, cancellation)));
        Assert.Equal(1, Volatile.Read(ref usageRefreshReads));
      } finally {
        releaseSeed.Set();
        releaseUsageSeed.Set();
        providerRelease.TrySetResult();
      }
    }

    static decimal Cost(JsonElement push) => push.GetProperty("Usage").GetProperty("Totals").GetProperty("CostUsd").GetDecimal();
  }

  [Fact]
  public async Task AFailedProjectionKeepsItsLastValueAndRetriesOnTheNextInvalidation() {
    using var database = new TemporaryDatabase();
    using UrdStore store = UrdStore.Open(database.Path);
    using var client = new FakeChatClient();
    await using var sessions = new SessionManager(store, _ => client);
    PrimarySession session = await sessions.CreatePrimaryAsync();
    using var deadline = new CancellationTokenSource(TestTimeout);
    var updates = Channel.CreateUnbounded<SessionMetricsUpdate>();
    int fail = 0;
    await using var publisher = new SessionMetricsPublisher(store.Snapshots.ReadMetricsBatch, store.Usage.ReadLifetimeTotals,
        (target, token) => Volatile.Read(ref fail) == 1 ? Task.FromException<SessionMetrics>(new InvalidDataException("fixture read failure"))
            : target.ReadMetricsAsync(token), id => store.ReadUsage(id, detail: false), (_, _) => { });
    var (subscription, replay) = Assert.Single(publisher.SubscribeBatch([(session, update => updates.Writer.TryWrite(update))]));
    using var subscribed = subscription;
    Assert.Null(replay);
    SessionMetricsUpdate good = await updates.Reader.ReadAsync(deadline.Token);
    Assert.NotNull(good.Metrics);
    Volatile.Write(ref fail, 1);
    publisher.InvalidateSnapshot(session.Id, 1);
    SessionMetricsUpdate stale = await updates.Reader.ReadAsync(deadline.Token);
    Assert.Equal(good with { SnapshotFailed = true }, stale);

    Volatile.Write(ref fail, 0);
    publisher.InvalidateUsage(session.Id);
    SessionMetricsUpdate recovered = await updates.Reader.ReadAsync(deadline.Token);
    Assert.Equal(good, recovered);
  }

  [Fact]
  public async Task FailedInitialUsageKeepsSnapshotAndRetriesOnInvalidationWithoutInitialFallback() {
    using var database = new TemporaryDatabase();
    using UrdStore store = UrdStore.Open(database.Path);
    using var client = new FakeChatClient();
    await using var sessions = new SessionManager(store, _ => client);
    PrimarySession session = await sessions.CreatePrimaryAsync();
    using var deadline = new CancellationTokenSource(TestTimeout);
    var updates = Channel.CreateUnbounded<SessionMetricsUpdate>();
    var failure = new InvalidDataException("batch failed");
    int usageReads = 0;
    await using var publisher = new SessionMetricsPublisher(store.Snapshots.ReadMetricsBatch, _ => throw failure,
        (target, token) => target.ReadMetricsAsync(token), id => {
          Interlocked.Increment(ref usageReads);
          return store.ReadUsage(id, detail: false);
        }, (id, error) => {
          Assert.Equal(session.Id, id);
          Assert.Same(failure, error);
        });
    var (subscription, _) = Assert.Single(publisher.SubscribeBatch([(session, update => updates.Writer.TryWrite(update))]));
    using var subscribed = subscription;
    SessionMetricsUpdate failed = await updates.Reader.ReadAsync(deadline.Token);
    Assert.NotNull(failed.Metrics);
    Assert.False(failed.SnapshotFailed);
    Assert.Null(failed.Usage);
    Assert.True(failed.UsageFailed);
    Assert.Equal(0, Volatile.Read(ref usageReads));

    publisher.InvalidateUsage(session.Id);
    SessionMetricsUpdate recovered = await updates.Reader.ReadAsync(deadline.Token);
    Assert.NotNull(recovered.Usage);
    Assert.False(recovered.UsageFailed);
    Assert.Equal(1, Volatile.Read(ref usageReads));
  }

  private static async Task<JsonElement> ReadMetricsEventAsync(SessionEventPage page, CancellationToken cancellation) {
    while (true) {
      SessionSseEvent message = Assert.IsType<SessionSseEvent>((await page.ReadNextAsync(cancellation)).Event);
      Assert.NotEqual("change", message.Name); // Metrics interest never watches the transcript.
      if (message.Name == "session-metrics")
        return JsonSerializer.SerializeToElement(message.Data);
    }
  }
}
