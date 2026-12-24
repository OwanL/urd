using System.Text.Json;
using System.Text.Json.Serialization;
using Urd.Core.Execution;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Urd.Core.ToolCallDisplay;
using Xunit;

namespace Urd.Backend.Tests.ToolCallDisplay;

public sealed class ToolCallLabelsTests {
  [Theory]
  [InlineData("cd /repo && FOO=bar proto run moon :test --log", "FOO=bar proto run moon :test --log", null)]
  [InlineData("export PATH=$PATH:/bin; sudo env A=1 rm -rf 'my files'", "sudo env A=1 rm -rf 'my files'", null)]
  [InlineData("cd /repo", "cd /repo", null)]
  [InlineData("cd - && pwd", "cd - && pwd", null)]
  [InlineData("sudo time env TEST=1 proto run moon :test --log; echo done", "sudo time env TEST=1 proto run moon :test --log; echo d…", null)]
  [InlineData("git status --short --branch", "git status", "--short --branch")]
  [InlineData("git status -sb", "git status", "-sb")]
  [InlineData("git status --short --porcelain", "git status --short --porcelain", null)]
  [InlineData("git push --force-with-lease", "git push --force-with-lease", null)]
  [InlineData("git status '--short'", "git status '--short'", null)]
  [InlineData("git status --short; echo done", "git status --short; echo done", null)]
  [InlineData("git status --short >out", "git status --short >out", null)]
  [InlineData("git status $FLAGS", "git status $FLAGS", null)]
  [InlineData("cd /repo && echo $(pwd)", "cd /repo && echo $(pwd)", null)]
  [InlineData("cd /repo && echo ok || echo fail", "cd /repo && echo ok || echo fail", null)]
  public void BashLabelsShowLiteralCommandsAndOnlyMuteSafeStatusFlags(string command, string title, string? detail) {
    ToolCallLabel label = ToolCallLabels.Create("bash", JsonSerializer.Serialize(new { command }), "/work");

    Assert.Equal(ToolCallIcon.Terminal, label.Icon);
    Assert.Equal(title, label.Title);
    Assert.Equal(detail, label.Detail);
    Assert.Null(label.Path);
  }

  [Fact]
  public void BashExcerptHasAUnicodeSafe56CharacterLimit() {
    string command = new string('a', 54) + "😀x";
    ToolCallLabel label = ToolCallLabels.Create("bash", JsonSerializer.Serialize(new { command }), "/work");
    Assert.Equal(new string('a', 54) + "…", label.Title);
    Assert.Null(label.Detail);
    Assert.Equal(new string('a', 56), ToolCallLabels.Create("bash", JsonSerializer.Serialize(new { command = new string('a', 56) }), "/work").Title);
  }

  [Fact]
  public void TruncatedBashMarksItsLiteralPrefix() {
    ToolCallLabel label = ToolCallLabels.Create("bash",
      "{\"command\":{\"$truncated\":\"proto run moon :test\",\"length\":4000}}", "/work");

    Assert.Equal("proto run moon :test…", label.Title);
    Assert.Null(label.Detail);
    ToolCallLabel status = ToolCallLabels.Create("bash",
      "{\"command\":{\"$truncated\":\"git status --short\",\"length\":100}}", "/work");
    Assert.Equal("git status --short…", status.Title);
    Assert.Null(status.Detail);
  }

  [Fact]
  public void FileLabelsIncludeLexicalPathAndToolSpecificDetails() {
    string workingDirectory = Path.Combine(Path.GetTempPath(), "urd-label-work");
    ToolCallLabel read = ToolCallLabels.Create("read",
      JsonSerializer.Serialize(new { path = "src/app.cs", offset = 40, limit = 81 }), workingDirectory);
    ToolCallLabel write = ToolCallLabels.Create("write",
      JsonSerializer.Serialize(new { path = "src/new.cs", content = "one\ntwo\nthree" }), workingDirectory);
    ToolCallLabel edit = ToolCallLabels.Create("edit",
      "{\"path\":\"src/edit.cs\",\"edits\":[{},{},{\"$omittedItems\":3}]}", workingDirectory);

    Assert.Equal("app.cs", read.Title);
    Assert.Equal("lines 40–120", read.Detail);
    Assert.Equal(Path.GetFullPath(Path.Combine(workingDirectory, "src/app.cs")), read.Path);
    Assert.Null(write.Detail);
    Assert.Equal(Path.GetFullPath(Path.Combine(workingDirectory, "src/new.cs")), write.Path);
    Assert.Equal("5 edits", edit.Detail);
    Assert.Equal(Path.GetFullPath(Path.Combine(workingDirectory, "src/edit.cs")), edit.Path);
  }

  [Theory]
  [InlineData("Read", ToolCallIcon.Read)]
  [InlineData("read_file", ToolCallIcon.Read)]
  [InlineData("Write", ToolCallIcon.Write)]
  [InlineData("write_file", ToolCallIcon.Write)]
  [InlineData("Edit", ToolCallIcon.Edit)]
  [InlineData("replace", ToolCallIcon.Edit)]
  public void FileAliasesUseFilePathAndFallbackIcon(string tool, ToolCallIcon icon) {
    string directory = Path.Combine(Path.GetTempPath(), "urd-label-work");
    ToolCallLabel label = ToolCallLabels.Create(tool, "{\"file_path\":\"src/file.cs\"}", directory);
    Assert.Equal(icon, label.Icon);
    Assert.Equal("file.cs", label.Title);
    Assert.Equal(Path.GetFullPath(Path.Combine(directory, "src/file.cs")), label.Path);
    Assert.Equal(new ToolCallLabel(icon, "", null, null), ToolCallLabels.Create(tool, "{malformed", directory));
  }

  [Theory]
  [InlineData("browser", "{\"action\":\"navigate\",\"url\":\"https://user:secret@example.com:444/private?token=secret#fragment\"}",
    ToolCallIcon.Browser, "navigate to example.com:444", null)]
  [InlineData("browser", "{\"action\":\"fill_form\",\"form\":[{\"value\":\"secret\"}]}",
    ToolCallIcon.Browser, "fill form", null)]
  [InlineData("browser", "{\"action\":\"not_an_action\",\"text\":\"secret\"}", ToolCallIcon.Browser, "", null)]
  [InlineData("browser", "{\"action\":\"saved_sites\"}", ToolCallIcon.Browser, "saved sites", null)]
  [InlineData("browser", "{malformed", ToolCallIcon.Browser, "", null)]
  [InlineData("web_read", "{\"url\":\"https://example.com/page\"}", ToolCallIcon.WebRead, "example.com", null)]
  [InlineData("web_search", "{\"query\":\"tool icons\"}", ToolCallIcon.WebSearch, "tool icons", null)]
  [InlineData("list_agents", "{}", ToolCallIcon.ListAgents, "live agents", null)]
  public void KnownToolsShowTheirSubjectInsteadOfTheRawToolName(string tool, string arguments,
      ToolCallIcon icon, string title, string? detail) {
    Assert.Equal(new ToolCallLabel(icon, title, detail, null), ToolCallLabels.Create(tool, arguments, null));
  }

  [Theory]
  [InlineData("{\"action\":\"navigate\",\"url\":\"https://example.com/path\",\"new_tab\":true}", "navigate to example.com", "new tab")]
  [InlineData("{\"action\":\"navigate\",\"url\":\"https://example.com/path\",\"new_tab\":false}", "navigate to example.com", null)]
  [InlineData("{\"action\":\"navigate\",\"url\":\"https://example.com/path\",\"new_tab\":\"true\"}", "navigate to example.com", null)]
  [InlineData("{\"action\":\"click\",\"url\":\"https://example.com/path\",\"new_tab\":true}", "click", null)]
  public void BrowserNavigationUsesSafeHostAndShowsOnlyKnownNewTabFlag(string arguments, string title, string? detail) {
    ToolCallLabel label = ToolCallLabels.Create("browser", arguments, null);

    Assert.Equal(title, label.Title);
    Assert.Equal(detail, label.Detail);
  }

  [Fact]
  public void SingleEditCountIsOmittedAndMultipleEditsRequireAValidFilename() {
    ToolCallLabel single = ToolCallLabels.Create("edit", "{\"path\":\"file.txt\",\"edits\":[{}]}", "/work");
    ToolCallLabel multipleWithoutPath = ToolCallLabels.Create("edit", "{\"edits\":[{},{}]}", "/work");
    ToolCallLabel multipleWithPath = ToolCallLabels.Create("edit", "{\"path\":\"file.txt\",\"edits\":[{},{}]}", "/work");

    Assert.Null(single.Detail);
    Assert.Null(multipleWithoutPath.Detail);
    Assert.Equal("2 edits", multipleWithPath.Detail);
  }

  [Fact]
  public void AliasReadRangesAndSkillLabelsAreDisplayed() {
    string directory = Path.Combine(Path.GetTempPath(), "skills", "diagnose");
    Assert.Equal("lines 4–6", ToolCallLabels.Create("Read", "{\"file_path\":\"a\",\"offset\":4,\"limit\":3}", directory).Detail);
    Assert.Equal("lines 4–6", ToolCallLabels.Create("read_file", "{\"file_path\":\"a\",\"start_line\":4,\"end_line\":6}", directory).Detail);
    Assert.Null(ToolCallLabels.Create("read_file", "{\"file_path\":\"a\",\"end_line\":6,\"$omitted\":1}", directory).Detail);
    Assert.Equal(ToolCallIcon.Skill, ToolCallLabels.Create("Read", "{\"file_path\":\"SKILL.md\"}", directory).Icon);
    Assert.Equal(ToolCallIcon.Skill, ToolCallLabels.Create("read_file", "{\"file_path\":\"SKILL.md\"}", directory).Icon);
  }

  [Theory]
  [InlineData("read", "skill.MD", "diagnose", ToolCallIcon.Skill)]
  [InlineData("read", "SKILL.md.bak", "SKILL.md.bak", ToolCallIcon.Read)]
  [InlineData("edit", "SKILL.md", "SKILL.md", ToolCallIcon.Edit)]
  [InlineData("write", "SKILL.md", "SKILL.md", ToolCallIcon.Write)]
  public void OnlySkillReadsShowTheSkillDirectory(string tool, string file, string title, ToolCallIcon icon) {
    string directory = Path.Combine(Path.GetTempPath(), "skills", "diagnose");
    ToolCallLabel label = ToolCallLabels.Create(tool, JsonSerializer.Serialize(new { path = file, limit = 3 }), directory);

    Assert.Equal(title, label.Title);
    Assert.Equal(icon, label.Icon);
    Assert.Equal(icon == ToolCallIcon.Skill ? null : Path.Combine(directory, file), label.Path);
    if (tool == "read")
      Assert.Equal(icon == ToolCallIcon.Skill ? null : "lines 1–3", label.Detail);
  }

  [Fact]
  public void PathsMayBeAbsoluteOrWindowsDriveSlashPathsWithoutFilesystemResolution() {
    string workingDirectory = Path.Combine(Path.GetTempPath(), "urd-label-work");
    string absolutePath = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "absolute.cs"));
    ToolCallLabel absolute = ToolCallLabels.Create("read",
      JsonSerializer.Serialize(new { path = absolutePath }), workingDirectory);
    ToolCallLabel driveSlash = ToolCallLabels.Create("read", "{\"path\":\"/c/Users/example/repo/file.cs\"}", workingDirectory);

    Assert.Equal(absolutePath, absolute.Path);
    Assert.Equal("absolute.cs", absolute.Title);
    if (OperatingSystem.IsWindows()) {
      Assert.Equal(Path.GetFullPath(@"c:\Users\example\repo\file.cs"), driveSlash.Path);
      Assert.Equal("file.cs", driveSlash.Title);
    } else {
      Assert.Equal(Path.GetFullPath("/c/Users/example/repo/file.cs"), driveSlash.Path);
    }
  }

  [Fact]
  public void OmittedReadArgumentsDoNotImplyDefaultRangeAndInvalidPathsAreSafe() {
    ToolCallLabel omitted = ToolCallLabels.Create("read", "{\"path\":\"file.txt\",\"limit\":2,\"$omitted\":1}", "/work");
    ToolCallLabel invalid = ToolCallLabels.Create("read", "{\"path\":\"\\u0000bad\"}", "/work");

    Assert.Null(omitted.Detail);
    Assert.Null(invalid.Path);
  }

  [Fact]
  public void TruncatedPathsLeaveOnlyTheToolGlyphAndWriteCountsRequireExactContent() {
    ToolCallLabel truncatedEditLabel = ToolCallLabels.Create("edit",
      "{\"path\":{\"$truncated\":\"src/partial.cs\",\"length\":3000},\"edits\":[{}]}", "/work");
    ToolCallLabel write = ToolCallLabels.Create("write",
      "{\"path\":\"file.txt\",\"content\":{\"$truncated\":\"first line\",\"length\":3000}}", "/work");

    Assert.Empty(truncatedEditLabel.Title);
    Assert.Null(truncatedEditLabel.Path);
    Assert.Null(truncatedEditLabel.Detail);
    Assert.Equal("file.txt", write.Title);
    Assert.Null(write.Detail);
    Assert.NotNull(write.Path);
  }

  [Fact]
  public void PendingCallLabelsUseShortTitlesAndCountKnownIds() {
    ToolCallLabel list = ToolCallLabels.Create("list_pending_calls", null, null);
    ToolCallLabel cancel = ToolCallLabels.Create("cancel_pending_calls",
      "{\"ids\":[\"a\",\"b\",{\"$omittedItems\":3}]}", null);

    Assert.Equal(ToolCallIcon.ListPending, list.Icon);
    Assert.Equal("pending calls", list.Title);
    Assert.Equal(ToolCallIcon.CancelPending, cancel.Icon);
    Assert.Equal("cancel 5 calls", cancel.Title);
    Assert.Null(cancel.Path);
  }

  [Fact]
  public void AgentQuestionLabelsShowRecipientPromptAndAnswerExcerptWithWireIcons() {
    ToolCallLabel ask = ToolCallLabels.Create("ask_agent",
      "{\"recipient\":\"worker\",\"prompt\":\"inspect the failing test\",\"wake\":true}", null);
    ToolCallLabel answer = ToolCallLabels.Create("answer_agent",
      "{\"answer\":{\"$truncated\":\"the test fails because\",\"length\":900}}", null);

    Assert.Equal(ToolCallIcon.AskAgent, ask.Icon);
    Assert.Equal("worker", ask.Title);
    Assert.Equal("inspect the failing test", ask.Detail);
    Assert.Equal(ToolCallIcon.AnswerAgent, answer.Icon);
    Assert.Equal("answer", answer.Title);
    Assert.Equal("the test fails because…", answer.Detail);

    var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false));
    using JsonDocument askJson = JsonDocument.Parse(JsonSerializer.Serialize(ask, options));
    using JsonDocument answerJson = JsonDocument.Parse(JsonSerializer.Serialize(answer, options));
    Assert.Equal("askAgent", askJson.RootElement.GetProperty("icon").GetString());
    Assert.Equal("answerAgent", answerJson.RootElement.GetProperty("icon").GetString());
  }

  [Fact]
  public void AgentQuestionLabelsRecogniseRecipientNameButNeverGuessBetweenConflictingTitles() {
    ToolCallLabel ask = ToolCallLabels.Create("ask_agent",
        """{"recipient_name":"Reviewer","prompt":"Check this"}""", null);
    ToolCallLabel conflict = ToolCallLabels.Create("ask_agent",
        """{"recipient":"One","recipient_name":"Two","prompt":"Check this"}""", null);

    Assert.Equal("Reviewer", ask.Title);
    Assert.Equal("Check this", ask.Detail);
    Assert.Equal("ask_agent", conflict.Title);
  }

  [Theory]
  [InlineData("ask_agent", ToolCallIcon.AskAgent)]
  [InlineData("answer_agent", ToolCallIcon.AnswerAgent)]
  public void AgentQuestionFallbacksKeepTheirIconAndToolName(string toolName, ToolCallIcon icon) {
    ToolCallLabel label = ToolCallLabels.Create(toolName, "{malformed", null);

    Assert.Equal(icon, label.Icon);
    Assert.Equal(toolName, label.Title);
    Assert.Null(label.Detail);
    Assert.Null(label.Path);
  }

  [Fact]
  public void UnknownToolsRenderCompactArgumentsAndMarkers() {
    ToolCallLabel label = ToolCallLabels.Create("mcp__search",
      "{\"query\":\"hello\\nworld\",\"options\":{\"mode\":\"fast\"},\"cursor\":{\"$truncated\":\"secret\",\"length\":99},\"$omitted\":2}", null);

    Assert.Equal(ToolCallIcon.Generic, label.Icon);
    Assert.Equal("mcp__search", label.Title);
    Assert.Equal("query=hello world, options={mode=fast}, cursor=…, $omitted=…", label.Detail);
    Assert.Null(label.Path);
  }

  [Theory]
  [InlineData("""{"options":{"$truncated":"literal","length":12}}""", "options={$truncated=literal, length=12}")]
  [InlineData("""{"$omitted":3,"$$omitted":4,"$omittedItems":8}""", "$omitted=3, $$omitted=4, $omittedItems=8")]
  [InlineData("""{"items":[{"$omitted":3},{"$omittedItems":8}]}""", "items=[{$omitted=3}, {$omittedItems=8}]")]
  public void LiteralMarkerNamesRemainArgumentData(string arguments, string expectedDetail) {
    string excerpt = ToolArgumentsExcerpt.Create(arguments);
    ToolCallLabel label = ToolCallLabels.Create("mcp__search", excerpt, null);

    Assert.Equal(expectedDetail, label.Detail);
  }

  [Fact]
  public void ArrayCountsDistinguishOmittedObjectMembersFromOmittedItems() {
    var edits = new List<object> {
      new Dictionary<string, int> { [new string('a', 129)] = 1, [new string('b', 129)] = 2 },
      new Dictionary<string, int> { ["$omittedItems"] = 99 }
    };
    edits.AddRange(Enumerable.Range(0, 19).Select(_ => new { oldText = "a", newText = "b" }));
    string excerpt = ToolArgumentsExcerpt.Create(JsonSerializer.Serialize(new { path = "file.txt", edits }));
    ToolCallLabel label = ToolCallLabels.Create("edit", excerpt, "/work");

    Assert.Equal("21 edits", label.Detail);
  }

  [Theory]
  [InlineData(null)]
  [InlineData("{malformed")]
  [InlineData("[]")]
  public void MissingOrMalformedExcerptsFallBackWithoutThrowing(string? excerpt) {
    ToolCallLabel label = ToolCallLabels.Create("read", excerpt, null);

    Assert.Equal(ToolCallIcon.Read, label.Icon);
    Assert.Empty(label.Title);
    Assert.Null(label.Detail);
    Assert.Null(label.Path);
  }

  [Fact]
  public void LabelSetDeduplicatesStartAndReturnedRowsByRequestAndCall() {
    Guid requestId = Guid.NewGuid();
    Guid executionId = Guid.NewGuid();
    var tool = new TranscriptToolFacts(requestId, "call", "read", true, false, ExecutionOutcome.Completed,
        true, null, null, false, false, false, "{\"path\":\"file.txt\"}");
    var start = new TranscriptEntryDescriptor(
        new(executionId, Guid.NewGuid(), TranscriptEntryKind.Tool, 0), null, null, tool);
    var returned = new TranscriptEntryDescriptor(
        new(executionId, Guid.NewGuid(), TranscriptEntryKind.ToolCompletion, 0), null, null, tool);

    string workingDirectory = Path.Combine(Path.GetTempPath(), "urd-label-set");
    IReadOnlyDictionary<string, ToolCallLabel> labels = ToolCallLabelSet.CreateLookup([start, returned], workingDirectory);

    ToolCallLabel label = Assert.Single(labels).Value;
    Assert.Equal("file.txt", label.Title);
    Assert.Equal(Path.GetFullPath(Path.Combine(workingDirectory, "file.txt")), label.Path);
  }

  [Fact]
  public void LabelsAreSingleLineAndEndTruncatedToTheirCaps() {
    ToolCallLabel label = ToolCallLabels.Create(new string('x', 140),
      JsonSerializer.Serialize(new { text = new string('y', 300) }), null);

    Assert.Equal(120, label.Title.Length);
    Assert.EndsWith("…", label.Title, StringComparison.Ordinal);
    Assert.Equal(240, label.Detail!.Length);
    Assert.EndsWith("…", label.Detail, StringComparison.Ordinal);
    Assert.DoesNotContain('\n', label.Title);
    Assert.DoesNotContain('\n', label.Detail);
  }
}
