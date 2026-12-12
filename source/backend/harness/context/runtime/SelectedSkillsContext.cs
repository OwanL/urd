using System.Security;

namespace Urd.Core.Context;

// Lists skills by name, description and path; the model reads a skill's file when needed.
// Source: harness/pi/packages/coding-agent/src/core/skills.ts (formatSkillsForPrompt).
internal static class SelectedSkillsContext {
  internal static string? Compose(IReadOnlyList<DiscoveredSkill> skills) {
    if (skills.Count == 0)
      return null;

    string entries = string.Concat(skills.Select(skill => $"""
          <skill>
            <name>{SecurityElement.Escape(skill.Name)}</name>
            <description>{SecurityElement.Escape(skill.Description)}</description>
            <location>{SecurityElement.Escape(skill.Path)}</location>
          </skill>

        """));
    return $"""
        The following skills provide specialized instructions for specific tasks.
        Read a skill's file when the task matches its description.
        Resolve relative paths from the directory containing SKILL.md unless the skill specifies a different base. Use absolute paths in tool commands.

        <available_skills>
        {entries}</available_skills>
        """;
  }
}
