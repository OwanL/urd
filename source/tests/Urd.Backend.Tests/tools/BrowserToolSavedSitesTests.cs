using System.Text.Json;
using Urd.Backend.Tests.Support;
using Urd.Core.Execution;
using Urd.Core.Storage;
using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Tools;

public sealed class BrowserToolSavedSitesTests {
  [Fact]
  public void FollowUpsContinuationsAndNestedHelpersShareTheOriginalHumanInput() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestProfileSecrets.Open(database.Path);
    Guid owner = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    TranscriptWorkFixture turn = TranscriptWorkFixture.Append(store, owner, 1);
    turn.Settle(store);
    Guid input = Assert.Single(StoredExecutions.Read(database)).SubmissionId;
    var requests = StoredExecutions.ReadRequests(database);
    Assert.Equal(2, requests.Count);
    Assert.All(requests, request => Assert.Equal(input, store.Sessions.ReadOriginatingInput(request.RequestId)));

    Guid continuation = Guid.NewGuid();
    Assert.NotNull(store.Continuations.Start(owner, 0,
        new(continuation, 0, turn.Run.ExecutionId, TestLlmSelection.Default, ResumePaused: false), accepting: true));
    Guid parentRequest = TranscriptWorkFixture.StartRequest(store, new(owner, continuation, 0));
    Assert.Equal(input, store.Sessions.ReadOriginatingInput(parentRequest));
    for (int depth = 0; depth < 2; depth++) {
      Guid child = store.Sessions.CreateSubagent(Guid.NewGuid(), owner, "helper", owningRequestId: parentRequest).Id;
      Guid assignment = store.UserMessages.AdmitAssignment(child, 0, "task", null, TestLlmSelection.Default, owner, true);
      parentRequest = TranscriptWorkFixture.StartRequest(store, new ExecutionIdentity(child, assignment, 0));
      Assert.Equal(input, store.Sessions.ReadOriginatingInput(parentRequest));
      owner = child;
    }
    Assert.Null(store.Sessions.ReadOriginatingInput(Guid.NewGuid()));
  }

  [Fact]
  public async Task ListingIsLocalReadOnlyAndOmitsCandidatesAndPrivateMetadata() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestProfileSecrets.Open(database.Path);
    string root = Path.GetDirectoryName(database.Path)!;
    await using var host = new BrowserHost(root, _ => throw new InvalidOperationException(), sites: store.BrowserSites);
    var tool = new BrowserTool(host);
    var context = new HarnessToolContext(Guid.NewGuid(), Guid.NewGuid(), "sites", null!);
    JsonElement arguments = JsonSerializer.SerializeToElement(new { action = "saved_sites" });
    Assert.Equal("[]", (await tool.RunAsync(arguments, context, CancellationToken.None)).Text);
    store.BrowserSites.Observe("https://candidate.example", Guid.NewGuid(), SiteEvidence.SignIn, null);
    store.BrowserSites.Observe("http://work.example:8080", null, SiteEvidence.SavedLogin, "Work");
    store.BrowserSites.Observe("https://work.example", null, SiteEvidence.SavedLogin, "bad\nhttps://not.example");
    for (int i = 0; i < 2; i++) {
      ToolOutput result = await tool.RunAsync(arguments, context, CancellationToken.None);
      Assert.Equal("""[{"origin":"https://work.example"},{"origin":"http://work.example:8080","name":"Work"}]""", result.Text);
    }
    Assert.False(Directory.Exists(Path.Combine(root, "playwright-profile")));
    Assert.Empty(host.Pages.List(context.SessionId));
  }
}
