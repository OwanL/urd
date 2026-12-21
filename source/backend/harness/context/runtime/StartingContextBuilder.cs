using System.Globalization;
using Microsoft.Extensions.AI;
using Urd.Core.Preferences;
using Urd.Core.Providers;
using Urd.Core.Tools;

namespace Urd.Core.Context;

// Composes agent guidance, session context, and available tools.
internal sealed class StartingContextBuilder {
  private static readonly StringComparer pathComparer = OperatingSystem.IsWindows()
      ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

  private readonly ToolCatalog toolCatalog;
  private readonly InstructionResourceDiscovery? instructionDiscovery;
  private readonly TimeProvider timeProvider;

  internal StartingContextBuilder(ToolCatalog toolCatalog, InstructionResourceDiscovery? instructionDiscovery = null, TimeProvider? timeProvider = null) {
    this.toolCatalog = toolCatalog ?? throw new ArgumentNullException(nameof(toolCatalog));
    this.instructionDiscovery = instructionDiscovery;
    this.timeProvider = timeProvider ?? TimeProvider.System;
  }

  internal StartingContext Create(StartingContextInput input, CancellationToken cancellation) {
    ArgumentNullException.ThrowIfNull(input);
    cancellation.ThrowIfCancellationRequested();
    AIFunctionDeclaration[] tools = toolCatalog.ForFamily(input.ModelFamily)
        .Select(AgentToolDeclaration.Create)
        .ToArray();
    return Compose(input, tools, cancellation);
  }

  // An inherited context supplies tools and instructions. Cold resumes use the non-model
  // fallback for categories that would otherwise require a selector.
  internal async Task<StartingContext> PrepareAsync(
      StartingContextInput input,
      Guid boundaryId,
      UserPreferences preferences,
      IReadOnlySet<string> runtimeProtectedTools,
      StartingResourcePruner? pruner,
      CancellationToken cancellation,
      StartingContext? inherited = null) {
    ArgumentNullException.ThrowIfNull(input);
    ArgumentNullException.ThrowIfNull(preferences);
    ArgumentNullException.ThrowIfNull(runtimeProtectedTools);
    cancellation.ThrowIfCancellationRequested();
    InstructionResourceDiscovery discovery = instructionDiscovery
        ?? throw new InvalidOperationException("Starting context preparation requires instruction resource discovery.");

    DiscoveredInstructionResources resources = input.WorkingDirectory is null
        ? new(Array.Empty<DiscoveredSkill>(), Array.Empty<DiscoveredInstructionDocument>())
        : await discovery.FindAsync(input.WorkingDirectory, preferences.SourceIgnores,
            preferences.ProtectedResources.Skills, preferences.ProtectedResources.Instructions, cancellation);
    cancellation.ThrowIfCancellationRequested();

    HashSet<string> selectedCapabilities = new(
        preferences.ProtectedResources.Tools ?? toolCatalog.Tools.Select(tool => tool.Name), StringComparer.Ordinal);
    selectedCapabilities.UnionWith(runtimeProtectedTools.Select(toolCatalog.CapabilityName));
    AIFunctionDeclaration[] allTools = toolCatalog.ForFamily(input.ModelFamily).Select(AgentToolDeclaration.Create).ToArray();
    var protectedSkills = ProtectedPaths(preferences.ProtectedResources.Skills);
    var selectedInstructionPaths = ProtectedPaths(preferences.ProtectedResources.Instructions);

    AIFunctionDeclaration[] toolCandidates = allTools
        .Where(tool => !selectedCapabilities.Contains(toolCatalog.CapabilityName(tool.Name)))
        .ToArray();
    DiscoveredSkill[]? skillCandidates = input.IncludeAllSkills ? null : resources.Skills
        .Where(skill => !protectedSkills.Contains(CanonicalPath(skill.Identity)))
        .ToArray();
    DiscoveredInstructionDocument[] instructionCandidates = resources.Instructions
        .Where(document => !selectedInstructionPaths.Contains(CanonicalPath(document.Identity)))
        .ToArray();

    string? indexWarning = IndexWarning(input.WorkingDirectory, resources.Index);

    int protectedToolCount = allTools.Length - toolCandidates.Length;
    int protectedInstructionCount = resources.Instructions.Count - instructionCandidates.Length;

    // Start all live selectors before joining, even when one fails or is cancelled.
    var toolPruning = inherited is null ? pruner?.PruneAsync(toolCandidates, protectedToolCount, cancellation) : null;
    if (inherited is not null)
      selectedCapabilities.UnionWith(inherited.Tools.Select(tool => toolCatalog.CapabilityName(tool.Name)));
    var skillPruning = skillCandidates is null ? null
        : pruner?.PruneAsync(skillCandidates, resources.Skills.Count - skillCandidates.Length, cancellation, indexWarning);
    var instructionPruning = inherited?.InstructionPaths is null
        ? pruner?.PruneAsync(instructionCandidates, protectedInstructionCount, cancellation, indexWarning) : null;
    if (inherited?.InstructionPaths is { } inheritedPaths)
      selectedInstructionPaths.UnionWith(inheritedPaths.Select(CanonicalPath));
    await Task.WhenAll(toolPruning ?? Task.CompletedTask, skillPruning ?? Task.CompletedTask,
        instructionPruning ?? Task.CompletedTask);
    cancellation.ThrowIfCancellationRequested();

    // Inherit capabilities across model families, but match fresh selections by exact offered name.
    AIFunctionDeclaration[] selectedTools = allTools;
    if (inherited is not null) {
      selectedTools = allTools.Where(tool => selectedCapabilities.Contains(toolCatalog.CapabilityName(tool.Name))).ToArray();
    } else if (toolPruning is not null) {
      var retainedNames = toolPruning.Result.Retained.Select(tool => tool.Name).ToHashSet(StringComparer.Ordinal);
      selectedTools = allTools.Where(tool => selectedCapabilities.Contains(toolCatalog.CapabilityName(tool.Name))
          || retainedNames.Contains(tool.Name)).ToArray();
    }

    var retainedSkillPaths = skillPruning?.Result.Retained
        .Select(skill => CanonicalPath(skill.Identity)).ToHashSet(pathComparer);
    var retainedSkills = input.IncludeAllSkills ? resources.Skills : resources.Skills
        .Where(skill => protectedSkills.Contains(CanonicalPath(skill.Identity))
            || retainedSkillPaths?.Contains(CanonicalPath(skill.Identity)) == true)
        .ToArray();
    HashSet<string> selectedProjectNames = retainedSkills
        .Where(skill => !discovery.IsPackagedSkill(skill))
        .Select(skill => skill.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
    DiscoveredSkill[] selectedSkills = retainedSkills
        .Where(skill => !discovery.IsPackagedSkill(skill)
            || protectedSkills.Contains(CanonicalPath(skill.Identity))
            || !selectedProjectNames.Contains(skill.Name))
        .ToArray();

    if (instructionPruning is not null)
      selectedInstructionPaths.UnionWith(instructionPruning.Result.Retained.Select(document => CanonicalPath(document.Identity)));
    DiscoveredInstructionDocument[] selectedInstructions = resources.Instructions
        .Where(document => selectedInstructionPaths.Contains(CanonicalPath(document.Identity)))
        .OrderBy(document => document.ScopeDepth)
        .ThenBy(document => document.Path, StringComparer.Ordinal)
        .ToArray();

    StartingContext context = Compose(input, selectedTools, cancellation, selectedSkills, selectedInstructions);
    cancellation.ThrowIfCancellationRequested();
    return context with {
      BoundaryId = boundaryId,
      InstructionPaths = selectedInstructions.Select(document => document.Identity).ToArray().AsReadOnly()
    };
  }

  private StartingContext Compose(
      StartingContextInput input,
      IReadOnlyList<AIFunctionDeclaration> tools,
      CancellationToken cancellation,
      IReadOnlyList<DiscoveredSkill>? skills = null,
      IReadOnlyList<DiscoveredInstructionDocument>? documents = null) {
    cancellation.ThrowIfCancellationRequested();
    string sessionGuidance = input.SessionKind switch {
      SessionKind.Primary => PrimarySessionGuidance.Text,
      SessionKind.Subagent => SubagentSessionGuidance.Text,
      _ => throw new ArgumentOutOfRangeException(nameof(input), input.SessionKind, "Unsupported session kind.")
    };
    var instructions = new List<ChatMessage> {
      new(ChatRole.System, SharedAgentGuidance.Text),
      new(ChatRole.System, sessionGuidance)
    };
    foreach (DiscoveredInstructionDocument document in documents ?? []) {
      cancellation.ThrowIfCancellationRequested();
      instructions.Add(new(ChatRole.System, document.GetText()));
    }
    if (skills is not null && SelectedSkillsContext.Compose(skills) is { } selectedSkills)
      instructions.Add(new(ChatRole.System, selectedSkills));
    // Keep session-specific environment and time after reusable guidance and skills.
    instructions.Add(new(ChatRole.System, SystemEnvironment.Describe(input.WorkingDirectory, timeProvider.GetUtcNow(), timeProvider.LocalTimeZone)));

    cancellation.ThrowIfCancellationRequested();
    return new(Array.AsReadOnly(instructions.ToArray()), Array.AsReadOnly(tools.ToArray()));
  }

  internal static HashSet<string> ProtectedPaths(IEnumerable<string> paths) => new(paths.Select(CanonicalPath), pathComparer);

  private static string CanonicalPath(string path) => Path.GetFullPath(path);

  // A non-complete index serves paths that may be missing or stale; the pruning statuses say so plainly.
  private static string? IndexWarning(string? workingDirectory, InstructionResourceIndexState index) {
    if (workingDirectory is null)
      return null;
    return index.Phase switch {
      InstructionResourceIndexPhase.Refreshing =>
          $"Index of {workingDirectory} is being refreshed; results may be stale.",
      InstructionResourceIndexPhase.Partial =>
          $"Index of {workingDirectory} incomplete: {index.MatchedFiles.ToString("N0", CultureInfo.InvariantCulture)} files found so far.",
      _ => null,
    };
  }
}
