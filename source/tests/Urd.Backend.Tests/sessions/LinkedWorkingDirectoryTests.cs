using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Urd.Backend.Tests.Support;
using Urd.Core.Context;
using Urd.Core.Preferences;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Xunit;
using static Urd.Backend.Tests.Support.TestAsync;

namespace Urd.Backend.Tests.Sessions;

public sealed class LinkedWorkingDirectoryTests : IDisposable {
  private readonly TemporaryDatabase database = new();
  private readonly string project;
  private readonly string link;
  private readonly string selection;

  public LinkedWorkingDirectoryTests() {
    string root = Path.GetDirectoryName(database.Path)!;
    string parent = Path.Combine(root, "nested", "physical");
    project = Directory.CreateDirectory(Path.Combine(parent, "project")).FullName;
    link = Path.Combine(root, "alias");
    TestDirectories.CreateLink(link, parent);
    selection = Path.Combine(link, "project");
  }

  public void Dispose() => database.Dispose();

  [Fact]
  public async Task ExplicitSelectionDiscoversSourcesWithoutFollowingLinksInsideTheProject() {
    using UrdStore store = TestStore.Open(database);
    var preferences = new PreferenceManager(store);
    using var deadline = new CancellationTokenSource(TestTimeout);
    string file = Path.Combine(project, "AGENTS.md");
    await File.WriteAllTextAsync(file, "Project marker.");
    string sibling = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(project)!, "sibling")).FullName;
    await File.WriteAllTextAsync(Path.Combine(sibling, "AGENTS.md"), "Outside the project.");
    TestDirectories.CreateLink(Path.Combine(project, "external"), sibling);
    await Assert.ThrowsAsync<IOException>(() => new FdResourceScanner().FindPathsAsync(selection, deadline.Token));

    preferences.SetWorkingDirectory(selection);
    await using var manager = new SessionManager(store, _ => throw new InvalidOperationException(),
        [new TestAgentTool("unused", (_, _, _) => throw new InvalidOperationException())], project);
    SourcePreview preview = await manager.PreviewSourcesAsync("instructions", new(), deadline.Token);
    Assert.Equal([file], preview.Paths);
    Assert.Equal(project, preferences.Read().SavedWorkingDirectory);
    PrimarySession session = await manager.CreatePrimaryAsync(selection);
    Assert.Equal(project, session.WorkingDirectory);
    Assert.Equal(Path.GetDirectoryName(project), await session.TryChangeWorkingDirectoryAsync(link));
    string lexicalParent = Path.GetDirectoryName(link)!;
    Assert.Equal(lexicalParent, await session.TryChangeWorkingDirectoryAsync(Path.Combine(link, "..")));
  }

  [Fact]
  public async Task PreparationResolvesExplicitPathsOnceButKeepsReplayIdentityAndLegacyDefaults() {
    using UrdStore store = TestStore.Open(database);
    store.Preferences.Update(current => current with { SavedWorkingDirectory = selection });
    await using var manager = new SessionManager(store, _ => throw new InvalidOperationException(),
        [new TestAgentTool("unused", (_, _, _) => throw new InvalidOperationException())], project);
    Guid id = Guid.NewGuid(), legacy = Guid.NewGuid();
    Assert.Equal(SessionPreparationStatus.Prepared, await manager.PreparePrimaryAsync(legacy, null, null));
    Assert.Equal(selection, store.Sessions.Read(legacy)!.WorkingDirectory);
    Assert.Equal(SessionPreparationStatus.Prepared, await manager.PreparePrimaryAsync(id, selection, null));
    Directory.Delete(link);
    Assert.Equal(SessionPreparationStatus.Prepared, await manager.PreparePrimaryAsync(id, selection, null));
    Assert.Equal(SessionPreparationStatus.Conflict, await manager.PreparePrimaryAsync(id, project, null));
    Assert.Equal(project, store.Sessions.Read(id)!.WorkingDirectory);
    await Assert.ThrowsAsync<ArgumentException>(() => manager.CreatePrimaryAsync(selection));
    Assert.Equal(selection, store.Preferences.Read().SavedWorkingDirectory);
  }

  [Fact]
  public async Task ConflictingAliasRuleExplainsRefusalAndDoesNotConsumePreparationId() {
    using (UrdStore store = TestStore.Open(database))
      new PreferenceManager(store).SetSourceIgnores(new() { Skills = [link] });
    await using var server = new RunningServer(RunningServer.OptionsFor(database));
    await server.WaitForReadyAsync();
    string path = $"/api/sessions/{Guid.NewGuid()}/preparation";
    Task<HttpResponseMessage> Prepare(string workingDirectory) => HttpTest.RequestAsync(server.Client, HttpMethod.Put, path,
        JsonContent.Create(new { workingDirectory, connectionIds = Array.Empty<Guid>() }));
    using var rejected = await Prepare(selection);
    Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
    var response = await rejected.Content.ReadFromJsonAsync<JsonElement>();
    Assert.Contains("source rule", response.GetProperty("error").GetString(), StringComparison.Ordinal);
    using var corrected = await Prepare(project);
    Assert.Equal(HttpStatusCode.OK, corrected.StatusCode);
  }

  [Fact]
  public void AliasRulesCannotBeSilentlyLostAndPhysicalRulesRemainValid() {
    using UrdStore store = TestStore.Open(database);
    var preferences = new PreferenceManager(store);
    preferences.SetSourceIgnores(new() { Instructions = [link] });
    Assert.Throws<LinkedDirectoryException>(() => preferences.SetWorkingDirectory(selection));
    preferences.SetSourceIgnores(new() { SkillIncludes = [Path.Combine(selection, "example")] });
    Assert.Throws<LinkedDirectoryException>(() => preferences.SetWorkingDirectory(selection));
    preferences.SetSourceIgnores(new() { Instructions = [project] });
    preferences.SetProtectedItems(ProtectedResourceCategory.Skills, [Path.Combine(selection, "example", "SKILL.md")]);
    Assert.Throws<LinkedDirectoryException>(() => preferences.SetWorkingDirectory(selection));
    Assert.Null(preferences.Read().SavedWorkingDirectory);
    preferences.SetProtectedItems(ProtectedResourceCategory.Skills, []);
    preferences.SetWorkingDirectory(selection);
    Assert.True(preferences.Read().SourceIgnores.IsIgnored(Path.Combine(preferences.Read().WorkingDirectory!, "AGENTS.md"), false));
  }
}
