using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Urd.Backend.Tests.Support;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Xunit;
using static Urd.Backend.Tests.Support.HttpTest;

namespace Urd.Backend.Tests.Hosting;

public sealed class FoldedTranscriptRoutesTests {
  [Fact]
  public async Task PositionRoutesOptIntoFoldingAndAcceptLargeSparseSetsInTheBody() {
    using var database = new TemporaryDatabase();
    Guid session;
    TranscriptWorkFixture turn;
    TranscriptEntryRef hidden;
    using (UrdStore store = UrdStore.Open(database.Path)) {
      session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
      turn = TranscriptWorkFixture.Append(store, session, toolCount: 2);
      turn.Settle(store, workingMs: 1234);
      hidden = store.Positions.LocateFraction(session, 0, 0).Entries
          .First(entry => entry.Position.Entry.Kind == TranscriptEntryKind.Tool).Position.Entry;
    }
    await using var server = new RunningServer(RunningServer.OptionsFor(database));
    await server.WaitForReadyAsync();
    string path = $"/api/sessions/{session:D}/positions";
    string exact = $"{path}/entries/{hidden.ExecutionId:D}/{hidden.EntryId:D}?expectedHistoryRevision=0&kind=tool";
    string locate = $"{path}/locate?expectedHistoryRevision=0&fraction=1";

    using (JsonDocument raw = await ReadWindowAsync(server.Client, HttpMethod.Get, exact + "&openWork=ignored")) {
      Assert.False(raw.RootElement.TryGetProperty("workVersion", out _));
      Assert.Equal(hidden.EntryId, TargetId(raw.RootElement));
      Assert.All(raw.RootElement.GetProperty("entries").EnumerateArray(), row => Assert.False(row.TryGetProperty("work", out _)));
    }
    long version;
    using (JsonDocument folded = await ReadWindowAsync(server.Client, HttpMethod.Get, exact + "&foldWork=true")) {
      version = folded.RootElement.GetProperty("workVersion").GetInt64();
      Assert.True(version > 0);
      Assert.Equal(turn.First.EntryId, TargetId(folded.RootElement));
      JsonElement entries = folded.RootElement.GetProperty("entries");
      JsonElement opener = Assert.Single(entries.EnumerateArray(), row => row.TryGetProperty("work", out _));
      Assert.Equal(turn.First.EntryId, opener.GetProperty("descriptor").GetProperty("entry").GetProperty("entryId").GetGuid());
      Assert.Equal(256L, opener.GetProperty("position").GetProperty("weight").GetInt64());
      AssertWork(opener.GetProperty("work"), turn, first: true);
      JsonElement answer = entries[entries.GetArrayLength() - 1];
      Assert.Equal(turn.Answer.EntryId, answer.GetProperty("position").GetProperty("entryId").GetGuid());
      Assert.False(answer.TryGetProperty("work", out _));
    }

    using (JsonDocument opened = await ReadWindowAsync(server.Client, HttpMethod.Get,
        exact + $"&foldWork=true&openWork={Guid.NewGuid():D},{turn.Run.ExecutionId:D}"))
      AssertOpened(opened.RootElement, turn, hidden, version);

    Guid[] largeSet = [.. Enumerable.Range(0, 240).Select(_ => Guid.NewGuid()), turn.Run.ExecutionId];
    using (JsonDocument posted = await ReadWindowAsync(server.Client, HttpMethod.Post, exact + "&foldWork=true", largeSet))
      AssertOpened(posted.RootElement, turn, hidden, version);
    using (JsonDocument latest = await ReadWindowAsync(server.Client, HttpMethod.Post, locate + "&foldWork=true", largeSet)) {
      Assert.Equal(version, latest.RootElement.GetProperty("workVersion").GetInt64());
      Assert.Equal(turn.Answer.EntryId, TargetId(latest.RootElement));
      Assert.Contains(latest.RootElement.GetProperty("entries").EnumerateArray(), row => row.TryGetProperty("work", out _));
    }
    using (HttpResponseMessage invalidGet = await RequestAsync(server.Client, HttpMethod.Get,
        exact + "&foldWork=true&openWork=invalid"))
      Assert.Equal(HttpStatusCode.BadRequest, invalidGet.StatusCode);
    using (HttpResponseMessage invalidPost = await RequestAsync(server.Client, HttpMethod.Post, exact, JsonContent.Create(largeSet)))
      Assert.Equal(HttpStatusCode.BadRequest, invalidPost.StatusCode);
    using HttpResponseMessage stale = await RequestAsync(server.Client, HttpMethod.Get,
        exact.Replace("Revision=0", "Revision=1", StringComparison.Ordinal) + "&foldWork=true");
    Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
  }

  private static async Task<JsonDocument> ReadWindowAsync(HttpClient client, HttpMethod method, string path, Guid[]? opens = null) {
    using HttpResponseMessage response = await RequestAsync(client, method, path, opens is null ? null : JsonContent.Create(opens));
    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    AssertPrivateResponse(response);
    return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
  }

  private static Guid TargetId(JsonElement root) => root.GetProperty("target").GetProperty("entryId").GetGuid();

  private static void AssertOpened(JsonElement root, TranscriptWorkFixture turn, TranscriptEntryRef hidden, long version) {
    Assert.Equal(hidden.EntryId, TargetId(root));
    Assert.Equal(version, root.GetProperty("workVersion").GetInt64());
    JsonElement tool = Assert.Single(root.GetProperty("entries").EnumerateArray(),
        row => row.GetProperty("position").GetProperty("entryId").GetGuid() == hidden.EntryId);
    AssertWork(tool.GetProperty("work"), turn, first: false);
  }

  private static void AssertWork(JsonElement work, TranscriptWorkFixture turn, bool first) {
    Assert.Equal(turn.Run.ExecutionId, work.GetProperty("executionId").GetGuid());
    Assert.Equal(first, work.GetProperty("first").GetBoolean());
    Assert.Equal(1234L, work.GetProperty("workingMs").GetInt64());
    JsonElement firstEntry = work.GetProperty("firstEntry");
    Assert.Equal(turn.Run.ExecutionId, firstEntry.GetProperty("executionId").GetGuid());
    Assert.Equal(turn.First.EntryId, firstEntry.GetProperty("entryId").GetGuid());
    Assert.Equal("text", firstEntry.GetProperty("kind").GetString());
    Assert.Equal(0L, firstEntry.GetProperty("historyRevision").GetInt64());
  }
}
