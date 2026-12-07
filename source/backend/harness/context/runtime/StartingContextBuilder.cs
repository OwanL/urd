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

  // An inherited context supplies tools and instructions. A cold resume without a pruner uses
  // the normal non-model fallback: all tools and only protected skills and instructions.
  internal async Task<StartingContext> PrepareAsync(
      StartingContextInput input,
      Guid boundaryId,
      string taskInput,
      UserPreferences preferences,
      IReadOnlySet<string> runtimeProtectedTools,
      StartingResourcePruner? pruner,
      CancellationToken cancellation,
      StartingContext? inherited = null) {
    ArgumentNullException.ThrowIfNull(input);
    ArgumentNullException.ThrowIfNull(taskInput);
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

    HashSet<string> protectedToolNames = new(
        preferences.ProtectedResources.Tools ?? toolCatalog.Tools.Select(tool => tool.Name), StringComparer.Ordinal);
    protectedToolNames.UnionWith(runtimeProtectedTools.Select(toolCatalog.CapabilityName));
    AIFunctionDeclaration[] allTools = toolCatalog.ForFamily(input.ModelFamily).Select(AgentToolDeclaration.Create).ToArray();
    var protectedSkills = ProtectedPaths(preferences.ProtectedResources.Skills);
    var protectedInstructions = ProtectedPaths(preferences.ProtectedResources.Instructions);

    AIFunctionDeclaration[] toolCandidates = allTools
        .Where(tool => !protectedToolNames.Contains(toolCatalog.CapabilityName(tool.Name)))
        .ToArray();
    DiscoveredSkill[] skillCandidates = resources.Skills
        .Where(skill => !protectedSkills.Contains(CanonicalPath(skill.Identity)))
        .ToArray();
    DiscoveredInstructionDocument[] instructionCandidates = resources.Instructions
        .Where(document => !protectedInstructions.Contains(CanonicalPath(document.Identity)))
        .ToArray();

    string? indexWarning = IndexWarning(input.WorkingDirectory, resources.Index);

    int protectedToolCount = allTools.Length - toolCandidates.Length;
    int protectedSkillCount = resources.Skills.Count - skillCandidates.Length;
    int protectedInstructionCount = resources.Instructions.Count - instructionCandidates.Length;

    // Start every independent category before awaiting any result. Task.WhenAll does not
    // complete until all three operations have settled, including fatal and cancelled work.
    Task<StartingResourcePruningResult<AIFunctionDeclaration>> toolPruning = inherited is null
        ? pruner?.PruneAsync(toolCandidates, protectedToolCount, cancellation) ?? Task.FromResult(
            new StartingResourcePruningResult<AIFunctionDeclaration>(toolCandidates))
        : Task.FromResult(Inherit(toolCandidates, tool => toolCatalog.CapabilityName(tool.Name),
            inherited.Tools.Select(tool => toolCatalog.CapabilityName(tool.Name)).ToHashSet(StringComparer.Ordinal)));
    Task<StartingResourcePruningResult<DiscoveredSkill>> skillPruning =
        pruner?.PruneAsync(skillCandidates, protectedSkillCount, cancellation, indexWarning) ?? Task.FromResult(
            new StartingResourcePruningResult<DiscoveredSkill>([]));
    Task<StartingResourcePruningResult<DiscoveredInstructionDocument>> instructionPruning =
        inherited?.InstructionPaths is { } inheritedPaths
        ? Task.FromResult(Inherit(instructionCandidates, document => CanonicalPath(document.Identity),
            inheritedPaths.Select(CanonicalPath).ToHashSet(pathComparer)))
        : pruner?.PruneAsync(instructionCandidates, protectedInstructionCount, cancellation, indexWarning) ?? Task.FromResult(
            new StartingResourcePruningResult<DiscoveredInstructionDocument>([]));
    await Task.WhenAll(toolPruning, skillPruning, instructionPruning);

    cancellation.ThrowIfCancellationRequested();
    HashSet<string> retainedToolNames = toolPruning.Result.Retained
        .Select(tool => tool.Name).ToHashSet(StringComparer.Ordinal);
    HashSet<string> retainedSkillPaths = skillPruning.Result.Retained
        .Select(skill => CanonicalPath(skill.Identity)).ToHashSet(pathComparer);
    HashSet<string> retainedInstructionPaths = instructionPruning.Result.Retained
        .Select(document => CanonicalPath(document.Identity)).ToHashSet(pathComparer);

    AIFunctionDeclaration[] selectedTools = allTools
        .Where(tool => protectedToolNames.Contains(toolCatalog.CapabilityName(tool.Name)) || retainedToolNames.Contains(tool.Name))
        .ToArray();
    DiscoveredSkill[] retainedSkills = resources.Skills
        .Where(skill => protectedSkills.Contains(CanonicalPath(skill.Identity))
            || retainedSkillPaths.Contains(CanonicalPath(skill.Identity)))
        .ToArray();
    HashSet<string> selectedProjectNames = retainedSkills
        .Where(skill => !discovery.IsPackagedSkill(skill))
        .Select(skill => skill.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
    DiscoveredSkill[] selectedSkills = retainedSkills
        .Where(skill => !discovery.IsPackagedSkill(skill)
            || protectedSkills.Contains(CanonicalPath(skill.Identity))
            || !selectedProjectNames.Contains(skill.Name))
        .ToArray();
    DiscoveredInstructionDocument[] selectedInstructions = resources.Instructions
        .Where(document => protectedInstructions.Contains(CanonicalPath(document.Identity))
            || retainedInstructionPaths.Contains(CanonicalPath(document.Identity)))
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

  private static StartingResourcePruningResult<T> Inherit<T>(
      IEnumerable<T> candidates, Func<T, string> getIdentity, HashSet<string> inherited) =>
      new(candidates.Where(candidate => inherited.Contains(getIdentity(candidate))).ToArray().AsReadOnly());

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
