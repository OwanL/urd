using Urd.Core.Context;
using Xunit;

namespace Urd.Backend.Tests.Context;

public sealed class SelectedSkillsContextTests {
  [Fact]
  public void FormatsOnlyTheSuppliedSelectedSkills() {
    var skills = new[] {
      new DiscoveredSkill("diagnose", "Inspect <state> & logs.", Path.GetFullPath("diagnose/SKILL.md")),
    };

    string text = SelectedSkillsContext.Compose(skills)!;

    Assert.Contains("unless the skill specifies a different base", text, StringComparison.Ordinal);
    Assert.Contains("<name>diagnose</name>", text, StringComparison.Ordinal);
    Assert.Contains("<description>Inspect &lt;state&gt; &amp; logs.</description>", text, StringComparison.Ordinal);
    Assert.Contains($"<location>{System.Security.SecurityElement.Escape(skills[0].Path)}</location>", text, StringComparison.Ordinal);
    Assert.Null(SelectedSkillsContext.Compose([]));
  }
}
