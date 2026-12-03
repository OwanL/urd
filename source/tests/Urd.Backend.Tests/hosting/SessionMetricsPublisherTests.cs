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
  public async Task PagesShareOneReaderAndCommitsRacingTheReadCoalesceToOneTrailingRead() {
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
    var releaseRead = Signal();
    var secondRead = Signal();
    int snapshotReads = 0;
    int usageReads = 0;
    await using var metrics = new SessionMetricsPublisher(ReadMetricsAsync, id => {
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
      releaseRead.TrySetResult();
      await secondRead.Task.WaitAsync(cancellation);

      JsonElement firstPush = await ReadMetricsEventAsync(firstPage, cancellation);
      JsonElement secondPush = await ReadMetricsEventAsync(secondPage, cancellation);
      Assert.True(JsonElement.DeepEquals(firstPush, secondPush));
      SessionSnapshot snapshot = await session.ReadSnapshotAsync(cancellation);
      Assert.Equal(snapshot.WorkingTime!.StartedAt,
          firstPush.GetProperty("Metrics").GetProperty("WorkingTime").GetProperty("StartedAt").GetDateTimeOffset());
      Assert.Equal(2, Volatile.Read(ref snapshotReads));
      Assert.Equal(1, Volatile.Read(ref usageReads));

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
      Assert.Equal(2, Volatile.Read(ref snapshotReads));
      Assert.Equal(2, Volatile.Read(ref usageReads));

      // Removing both interests drops the shared cached values and does not schedule more reads.
      await firstPage.UpdateAsync(sessions, open, [], cancellation);
      await secondPage.UpdateAsync(sessions, open, [], cancellation);
      store.Usage.Update(charge with { FinishedAt = DateTimeOffset.UtcNow, CostUsd = 1.5m, IsEstimate = false });
      await firstPage.UpdateAsync(sessions, open, [], cancellation, metrics: open);
      JsonElement resubscribed = await ReadMetricsEventAsync(firstPage, cancellation);
      Assert.Equal(1.5m, resubscribed.GetProperty("Usage").GetProperty("Totals").GetProperty("CostUsd").GetDecimal());
      Assert.Equal(3, Volatile.Read(ref snapshotReads));
      Assert.Equal(3, Volatile.Read(ref usageReads));
    } finally {
      store.Usage.Changed -= metrics.InvalidateUsage;
      releaseRead.TrySetResult();
      providerRelease.TrySetResult();
    }

    async Task<SessionMetrics> ReadMetricsAsync(PrimarySession target, CancellationToken token) {
      int read = Interlocked.Increment(ref snapshotReads);
      SessionMetrics snapshot = await target.ReadMetricsAsync(token);
      if (read == 1) {
        firstRead.TrySetResult();
        await releaseRead.Task.WaitAsync(token);
      } else if (read == 2) {
        secondRead.TrySetResult();
      }
      return snapshot;
    }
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
    await using var publisher = new SessionMetricsPublisher((target, token) => Volatile.Read(ref fail) == 1
        ? Task.FromException<SessionMetrics>(new InvalidDataException("fixture read failure"))
        : target.ReadMetricsAsync(token), id => store.ReadUsage(id, detail: false), (_, _) => { });
    using IDisposable subscription = publisher.Subscribe(session, update => updates.Writer.TryWrite(update), out var replay);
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

  private static async Task<JsonElement> ReadMetricsEventAsync(SessionEventPage page, CancellationToken cancellation) {
    while (true) {
      SessionSseEvent message = Assert.IsType<SessionSseEvent>((await page.ReadNextAsync(cancellation)).Event);
      Assert.NotEqual("change", message.Name); // Metrics interest never watches the transcript.
      if (message.Name == "session-metrics")
        return JsonSerializer.SerializeToElement(message.Data);
    }
  }
}
