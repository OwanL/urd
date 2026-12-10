using System.Net;
using System.Text.Json;
using Urd.Backend.Tests.Support;
using Xunit;
using static Urd.Backend.Tests.Support.HttpTest;

namespace Urd.Backend.Tests.Hosting;

public sealed class SourceIgnoreRoutesTests {
  [Fact]
  public async Task SaveRereadAndPreviewFilterDiscoveredInstructions() {
    using var database = new TemporaryDatabase();
    var options = RunningServer.OptionsForIsolatedWorkspace(database);
    string directory = Path.Combine(Path.GetDirectoryName(database.Path)!, "workspace");
    string file = Path.Combine(directory, "CLAUDE.md");
    await File.WriteAllTextAsync(file, "Project instructions.");

    await using (var server = new RunningServer(options)) {
      await server.WaitForReadyAsync();
      JsonElement enabled = await PostAsync(server.Client, "/api/preferences/source-preview", new {
        category = "instructions", rules = new { paths = Array.Empty<string>(), filenames = Array.Empty<string>() }
      });
      Assert.Equal(file, Assert.Single(enabled.GetProperty("paths").EnumerateArray()).GetString());
      Assert.Equal(1, enabled.GetProperty("eligibleCount").GetInt32());
      Assert.True(enabled.GetProperty("estimatedTokens").GetInt32() > 0);
      Assert.Contains(enabled.GetProperty("filenames").EnumerateArray(), name => name.GetString() == "CLAUDE.md");
      JsonElement skillsPreview = await PostAsync(server.Client, "/api/preferences/source-preview", new {
        category = "skills", rules = new { paths = Array.Empty<string>(), filenames = Array.Empty<string>() }
      });
      Assert.Empty(skillsPreview.GetProperty("filenames").EnumerateArray());

      JsonElement ignored = await PostAsync(server.Client, "/api/preferences/source-preview", new {
        category = "instructions", rules = new { paths = new[] { file }, filenames = Array.Empty<string>() }
      });
      Assert.Equal(file, Assert.Single(ignored.GetProperty("paths").EnumerateArray()).GetString());
      Assert.Equal(0, ignored.GetProperty("eligibleCount").GetInt32());

      await PostAsync(server.Client, "/api/preferences/source-ignores", new {
        category = "instructions", paths = new[] { file }, filenames = Array.Empty<string>()
      });
      await AssertSavedAsync(server.Client, file);
    }

    await using var restarted = new RunningServer(options);
    await restarted.WaitForReadyAsync();
    await AssertSavedAsync(restarted.Client, file);
  }

  [Fact]
  public async Task IncludesAffectPreviewAndCategoryUpdatesPreserveOtherIncludes() {
    using var database = new TemporaryDatabase();
    string root = Path.Combine(Path.GetDirectoryName(database.Path)!, "workspace");
    string child = Path.Combine(root, "child");
    Directory.CreateDirectory(child);
    await File.WriteAllTextAsync(Path.Combine(child, "AGENTS.md"), "Instructions");
    await using var server = new RunningServer(RunningServer.OptionsForIsolatedWorkspace(database));
    await server.WaitForReadyAsync();
    JsonElement preview = await PostAsync(server.Client, "/api/preferences/source-preview", new {
      category = "instructions", rules = new { paths = new[] { root }, includes = new[] { child }, filenames = Array.Empty<string>() }
    });
    Assert.Equal(1, preview.GetProperty("eligibleCount").GetInt32());
    await PostAsync(server.Client, "/api/preferences/source-ignores", new {
      category = "skills", paths = new[] { root }, includes = new[] { child }, filenames = Array.Empty<string>()
    });
    JsonElement saved = await PostAsync(server.Client, "/api/preferences/source-ignores", new {
      category = "instructions", paths = new[] { root }, includes = new[] { child }, filenames = Array.Empty<string>()
    });
    JsonElement rules = saved.GetProperty("sourceIgnores");
    Assert.Equal(child, Assert.Single(rules.GetProperty("instructionIncludes").EnumerateArray()).GetString());
    Assert.Equal(child, Assert.Single(rules.GetProperty("skillIncludes").EnumerateArray()).GetString());
    using HttpResponseMessage invalid = await RequestAsync(server.Client, HttpMethod.Post, "/api/preferences/source-ignores",
        JsonBody("""{"category":"skills","paths":[],"includes":["relative"],"filenames":[]}"""));
    Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
  }

  [Fact]
  public async Task InvalidRequestsDoNotReplaceSavedRules() {
    using var database = new TemporaryDatabase();
    await using var server = new RunningServer(RunningServer.OptionsForIsolatedWorkspace(database));
    await server.WaitForReadyAsync();
    string file = Path.Combine(Path.GetDirectoryName(database.Path)!, "workspace", "AGENTS.md");
    await PostAsync(server.Client, "/api/preferences/source-ignores", new {
      category = "instructions", paths = new[] { file }, filenames = Array.Empty<string>()
    });

    foreach (object invalid in new object[] {
      new { category = "tools", paths = Array.Empty<string>(), filenames = Array.Empty<string>() },
      new { category = "instructions", paths = new[] { "relative" }, filenames = Array.Empty<string>() },
      new { category = "instructions", paths = Array.Empty<string>(), filenames = new[] { "notes/AGENTS.md" } },
      new { category = "instructions", paths = (string[]?)null, filenames = Array.Empty<string>() }
    }) {
      using HttpResponseMessage response = await RequestAsync(server.Client, HttpMethod.Post,
          "/api/preferences/source-ignores", JsonBody(JsonSerializer.Serialize(invalid)));
      Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
      await AssertSavedAsync(server.Client, file);
    }

    using HttpResponseMessage preview = await RequestAsync(server.Client, HttpMethod.Post,
        "/api/preferences/source-preview", JsonBody("""{"category":"tools","rules":{"paths":[],"filenames":[]}}"""));
    Assert.Equal(HttpStatusCode.BadRequest, preview.StatusCode);
    using HttpResponseMessage missing = await RequestAsync(server.Client, HttpMethod.Post,
        "/api/preferences/source-preview", JsonBody("""{"category":"instructions","rules":{"paths":[]}}"""));
    Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
  }

  [Fact]
  public async Task SkillUpdatePreservesInstructionRulesAndFilenames() {
    using var database = new TemporaryDatabase();
    await using var server = new RunningServer(RunningServer.OptionsForIsolatedWorkspace(database));
    await server.WaitForReadyAsync();
    string root = Path.Combine(Path.GetDirectoryName(database.Path)!, "workspace");
    string instruction = Path.Combine(root, "AGENTS.md");
    string skill = Path.Combine(root, "skill");
    await PostAsync(server.Client, "/api/preferences/source-ignores", new {
      category = "instructions", paths = new[] { instruction, instruction }, filenames = new[] { "claude.md" }
    });
    await PostAsync(server.Client, "/api/preferences/source-ignores", new {
      category = "skills", paths = new[] { skill }, filenames = Array.Empty<string>()
    });
    using HttpResponseMessage response = await RequestAsync(server.Client, HttpMethod.Get, "/api/preferences");
    using JsonDocument document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    JsonElement rules = document.RootElement.GetProperty("sourceIgnores");
    Assert.Equal(instruction, Assert.Single(rules.GetProperty("instructions").EnumerateArray()).GetString());
    Assert.Equal(skill, Assert.Single(rules.GetProperty("skills").EnumerateArray()).GetString());
    Assert.Equal("CLAUDE.md", Assert.Single(rules.GetProperty("filenames").EnumerateArray()).GetString());
  }

  [Fact]
  public async Task CombinedPreviewHonorsAnEmptyFolderRuleWhenBothKindsAppear() {
    using var database = new TemporaryDatabase();
    var options = RunningServer.OptionsForIsolatedWorkspace(database);
    string root = Path.Combine(Path.GetDirectoryName(database.Path)!, "workspace");
    string folder = Path.Combine(root, "future");
    Directory.CreateDirectory(folder);
    string guidance = Path.Combine(folder, "AGENTS.md");
    string skill = Path.Combine(folder, "SKILL.md");
    string packaged = Path.Combine(AppContext.BaseDirectory, "skills");
    await using var server = new RunningServer(options);
    await server.WaitForReadyAsync();
    await PostAsync(server.Client, "/api/preferences/source-selection", new { path = packaged, kind = "skills", included = false });
    JsonElement saved = await PostAsync(server.Client, "/api/preferences/source-selection", new { path = folder, kind = "directory", included = false });
    JsonElement empty = await ReadAsync(server.Client, "/api/preferences/sources");
    Assert.Equal(root, empty.GetProperty("workingDirectory").GetString());
    Assert.True(JsonElement.DeepEquals(saved.GetProperty("sourceIgnores"), empty.GetProperty("rules")));
    Assert.Equal(folder, Assert.Single(empty.GetProperty("rules").GetProperty("instructions").EnumerateArray()).GetString());
    Assert.Contains(empty.GetProperty("rules").GetProperty("skills").EnumerateArray(), path => path.GetString() == folder);
    Assert.Contains(empty.GetProperty("filenames").EnumerateArray(), name => name.GetString() == "AGENTS.md");
    Assert.Empty(empty.GetProperty("instructions").GetProperty("paths").EnumerateArray());
    string packagedSkill = Path.Combine(packaged, "customize-urd", "SKILL.md");
    Assert.Contains(empty.GetProperty("skills").GetProperty("paths").EnumerateArray(), path => path.GetString() == packagedSkill);

    await File.WriteAllTextAsync(guidance, "Project instructions.");
    await File.WriteAllTextAsync(skill, "---\nname: future\ndescription: A future skill.\n---\n");
    using var deadline = new CancellationTokenSource(TestAsync.TestTimeout);
    JsonElement discovered = await ReadAsync(server.Client, "/api/preferences/sources");
    while (!PreviewContains(discovered, "instructions", guidance) || !PreviewContains(discovered, "skills", skill)) {
      await Task.Delay(20, deadline.Token);
      discovered = await ReadAsync(server.Client, "/api/preferences/sources");
    }
    foreach (string kind in new[] { "instructions", "skills" }) {
      JsonElement category = discovered.GetProperty(kind);
      Assert.Equal(4, category.EnumerateObject().Count());
      Assert.Equal(0, category.GetProperty("eligibleCount").GetInt32());
      Assert.Equal(0, category.GetProperty("estimatedTokens").GetInt32());
      Assert.True(category.GetProperty("partial").ValueKind is JsonValueKind.True or JsonValueKind.False);
    }

    await PostAsync(server.Client, "/api/preferences/source-filename", new { filename = "agents.md", ignored = true });
    await PostAsync(server.Client, "/api/preferences/source-selection", new { path = folder, kind = "directory", included = true });
    JsonElement included = await ReadAsync(server.Client, "/api/preferences/sources");
    Assert.Equal(0, included.GetProperty("instructions").GetProperty("eligibleCount").GetInt32());
    Assert.Equal(1, included.GetProperty("skills").GetProperty("eligibleCount").GetInt32());
    await PostAsync(server.Client, "/api/preferences/source-filename", new { filename = "AGENTS.md", ignored = false });
    JsonElement enabled = await ReadAsync(server.Client, "/api/preferences/sources");
    Assert.Equal(1, enabled.GetProperty("instructions").GetProperty("eligibleCount").GetInt32());
    Assert.True(enabled.GetProperty("instructions").GetProperty("estimatedTokens").GetInt32() > 0);

    JsonElement removed = await PostAsync(server.Client, "/api/preferences/source-path-rule/remove",
        new { path = packaged, kind = "skills", rule = "exclude" });
    Assert.Empty(removed.GetProperty("sourceIgnores").GetProperty("skills").EnumerateArray());
  }

  [Fact]
  public async Task InvalidSourceOperationsPreservePreferences() {
    using var database = new TemporaryDatabase();
    await using var server = new RunningServer(RunningServer.OptionsForIsolatedWorkspace(database));
    await server.WaitForReadyAsync();
    string path = Path.Combine(Path.GetDirectoryName(database.Path)!, "workspace", "folder");
    JsonElement saved = await PostAsync(server.Client, "/api/preferences/source-selection",
        new { path, kind = "directory", included = false });
    foreach ((string route, string body) in new[] {
      ("source-selection", """{"path":PATH,"kind":"directory"}"""),
      ("source-selection", """{"path":PATH,"kind":"instructions","included":null}"""),
      ("source-selection", """{"path":PATH,"kind":"Directory","included":true}"""),
      ("source-selection", """{"path":"","kind":"skills","included":true}"""),
      ("source-selection", """{"path":"child","kind":"skills","included":true}"""),
      ("source-filename", """{"filename":"CLAUDE.md"}"""),
      ("source-filename", """{"filename":"CLAUDE.md","ignored":"false"}"""),
      ("source-filename", """{"filename":"notes/CLAUDE.md","ignored":false}"""),
      ("source-path-rule/remove", """{"path":PATH,"kind":"directory","rule":"exclude"}"""),
      ("source-path-rule/remove", """{"path":PATH,"kind":"instructions","rule":"Exclude"}"""),
      ("source-path-rule/remove", """{"path":"relative","kind":"instructions","rule":"exclude"}""")
    }) {
      using HttpResponseMessage response = await RequestAsync(server.Client, HttpMethod.Post,
          $"/api/preferences/{route}", JsonBody(body.Replace("PATH", JsonSerializer.Serialize(path), StringComparison.Ordinal)));
      Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }
    Assert.True(JsonElement.DeepEquals(saved, await ReadAsync(server.Client, "/api/preferences")));
  }

  private static bool PreviewContains(JsonElement preview, string kind, string path) =>
      preview.GetProperty(kind).GetProperty("paths").EnumerateArray().Any(entry => entry.GetString() == path);

  private static async Task<JsonElement> ReadAsync(HttpClient client, string path) {
    using HttpResponseMessage response = await RequestAsync(client, HttpMethod.Get, path);
    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    using JsonDocument document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    return document.RootElement.Clone();
  }

  private static async Task AssertSavedAsync(HttpClient client, string file) {
    using HttpResponseMessage response = await RequestAsync(client, HttpMethod.Get, "/api/preferences");
    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    using JsonDocument document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    JsonElement rules = document.RootElement.GetProperty("sourceIgnores");
    Assert.Equal(file, Assert.Single(rules.GetProperty("instructions").EnumerateArray()).GetString());
    Assert.Empty(rules.GetProperty("filenames").EnumerateArray());
  }

  private static async Task<JsonElement> PostAsync(HttpClient client, string path, object body) {
    using HttpResponseMessage response = await RequestAsync(client, HttpMethod.Post, path,
        JsonBody(JsonSerializer.Serialize(body)));
    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    using JsonDocument document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    return document.RootElement.Clone();
  }
}
