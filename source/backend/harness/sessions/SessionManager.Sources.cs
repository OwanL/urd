using Urd.Core.Preferences;

namespace Urd.Core.Sessions;

public sealed partial class SessionManager {
  public async Task<SourcePreview> PreviewSourcesAsync(string category, SourceIgnoreRules rules, CancellationToken cancellation) {
    ArgumentNullException.ThrowIfNull(rules);
    bool skills = category switch {
      "instructions" => false,
      "skills" => true,
      _ => throw new ArgumentException("Source category must be 'instructions' or 'skills'.", nameof(category)),
    };
    SourceIgnoreRules normalized = rules.Normalize();
    UserPreferences defaults = await registry.RunOpenAsync(() => preferences.Read(fallbackWorkingDirectory), cancellation);
    return await PreviewSourcesAsync(skills, normalized, defaults, cancellation);
  }

  internal async Task<(SourceIgnoreRules Rules, SourcePreview Instructions, SourcePreview Skills)> PreviewSourcesAsync(
      CancellationToken cancellation) {
    UserPreferences snapshot = await registry.RunOpenAsync(() => preferences.Read(fallbackWorkingDirectory), cancellation);
    SourceIgnoreRules rules = snapshot.SourceIgnores;
    SourcePreview instructions = await PreviewSourcesAsync(skills: false, rules, snapshot, cancellation);
    SourcePreview skills = await PreviewSourcesAsync(skills: true, rules, snapshot, cancellation);
    return (rules, instructions, skills);
  }

  private Task<SourcePreview> PreviewSourcesAsync(bool skills, SourceIgnoreRules rules, UserPreferences defaults,
      CancellationToken cancellation) => store.InstructionDiscovery.PreviewAsync(defaults.WorkingDirectory!, skills, rules,
          skills ? defaults.ProtectedResources.Skills : defaults.ProtectedResources.Instructions, cancellation);
}
