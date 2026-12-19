namespace Urd.Core.Preferences;

public sealed record UserPreferences(string? SavedWorkingDirectory, int? CompactionTriggerTokenCount) {
  internal string? FallbackWorkingDirectory { get; init; }
  public string? WorkingDirectory => SavedWorkingDirectory ?? FallbackWorkingDirectory;
  public const int DefaultMaxSubagentDepth = 4;
  public int MaxSubagentDepth { get; init; } = DefaultMaxSubagentDepth;
  public bool LanHostingEnabled { get; init; }
  public UiPreferences Ui { get; init; } = new();
  public AuxiliaryModelPreferences ModelChoices { get; init; } = new();
  public IReadOnlyList<ModelFavorite> ModelFavorites { get; init; } = [];
  public IReadOnlyList<ModelIdentity> HiddenModels { get; init; } = [];
  // Null allows all available providers; an empty list allows none.
  public IReadOnlyList<Guid>? SubagentProviderConnectionIds { get; init; }
  public ProtectedResourcePreferences ProtectedResources { get; init; } = new();
  public SourceIgnoreRules SourceIgnores { get; init; } = new();
}
