using System.Text.Json;
using Urd.Backend.Tests.Support;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Urd.Server;
using Xunit;

namespace Urd.Backend.Tests.Hosting;

internal sealed class TranscriptWatchFixture : IAsyncDisposable {
  private readonly TemporaryDatabase temporaryDatabase;

  internal TranscriptWatchFixture(TimeSpan? reconciliationInterval = null) {
    temporaryDatabase = new TemporaryDatabase();
    Store = UrdStore.Open(temporaryDatabase.Path);
    Sessions = new SessionManager(Store, _ => throw new InvalidOperationException("No provider request."));
    Publisher = new TranscriptSyncPublisher(Store, Sessions, (_, error) => throw error, reconciliationInterval ?? TimeSpan.FromHours(1));
    Page = new SessionEventPage(Sessions.BootId, _ => { }, transcriptPublisher: Publisher);
    Deadline = new CancellationTokenSource(TestAsync.TestTimeout);
  }

  internal UrdStore Store { get; }
  internal SessionManager Sessions { get; }
  internal TranscriptSyncPublisher Publisher { get; }
  internal SessionEventPage Page { get; }
  internal CancellationTokenSource Deadline { get; }

  public async ValueTask DisposeAsync() {
    using var database = temporaryDatabase;
    using var store = Store;
    await using var sessions = Sessions;
    await using var publisher = Publisher;
    using var page = Page;
    using var deadline = Deadline;
  }

  internal static async Task<JsonElement> ReadFrameAsync(SessionEventPage page, string name, Guid request,
      CancellationToken cancellation, bool singlePart = false) {
    while (true) {
      var next = await page.ReadNextAsync(cancellation);
      Assert.False(next.Closed);
      if (next.Transcript is not { } frame || frame.RequestId != request)
        continue;
      if (name != "transcriptReset")
        Assert.NotEqual("transcriptReset", frame.Frame.Name);
      if (frame.Frame.Name == name) {
        using var json = JsonDocument.Parse(frame.Frame.Body);
        if (singlePart) {
          var parts = json.RootElement.GetProperty("partCount");
          if (parts.ValueKind != JsonValueKind.Null)
            Assert.Equal(1, parts.GetInt32());
        }
        return json.RootElement.Clone();
      }
    }
  }
}
