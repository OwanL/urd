using Urd.Core.Providers;
using Urd.Core.Storage;

namespace Urd.Core.Preferences;

// Validates and persists application preferences without owning the shared store.
public sealed class PreferenceManager {
  private readonly UrdStore store;

  public PreferenceManager(UrdStore store) {
    ArgumentNullException.ThrowIfNull(store);
    this.store = store;
  }

  public UserPreferences Read(string? fallbackWorkingDirectory = null) =>
      WithWorkingDirectoryFallback(store.Preferences.Read(), fallbackWorkingDirectory);

  private static UserPreferences WithWorkingDirectoryFallback(UserPreferences persisted, string? fallbackWorkingDirectory = null) =>
      persisted.SavedWorkingDirectory is not null ? persisted : persisted with {
        FallbackWorkingDirectory = fallbackWorkingDirectory ?? Path.GetPathRoot(Environment.CurrentDirectory)
      };

  public void SetLanHostingEnabled(bool enabled) =>
      store.Preferences.Update(preferences => preferences with { LanHostingEnabled = enabled });

  public UserPreferences SetUi(bool? alwaysAnimate, bool? attentionSounds, UiPreferences? expected = null) {
    if (alwaysAnimate is null && attentionSounds is null)
      throw new ArgumentException("At least one UI preference must be supplied.");

    return store.Preferences.Update(preferences => {
      UiPreferences current = preferences.Ui;
      if (expected is not null && ((alwaysAnimate.HasValue && current.AlwaysAnimate != expected.AlwaysAnimate)
          || (attentionSounds.HasValue && current.AttentionSounds != expected.AttentionSounds)))
        throw new PreferenceChangedException();
      UiPreferences updated = current with {
        AlwaysAnimate = alwaysAnimate ?? current.AlwaysAnimate,
        AttentionSounds = attentionSounds ?? current.AttentionSounds
      };
      return updated == current ? preferences : preferences with { Ui = updated };
    });
  }

  public void SetWorkingDirectory(string? path, ExpectedPreference<string?>? expected = null) {
    var selection = path is null ? null : WorkingDirectorySelection.Open(path);
    store.Preferences.Update(preferences => {
      expected?.Check(preferences.SavedWorkingDirectory);
      return preferences with { SavedWorkingDirectory = selection?.CheckRules(preferences) };
    });
    if (selection is not null)
      store.WarmInstructionResources();
  }

  public void SetCompactionTriggerTokenCount(int? compactionTriggerTokenCount, ExpectedPreference<int?>? expected = null) {
    if (compactionTriggerTokenCount is <= 0)
      throw new ArgumentOutOfRangeException(nameof(compactionTriggerTokenCount),
          "Compaction trigger token count must be a positive integer or null.");

    store.Preferences.Update(preferences => {
      expected?.Check(preferences.CompactionTriggerTokenCount);
      return preferences with { CompactionTriggerTokenCount = compactionTriggerTokenCount };
    });
  }

  public void SetModelChoice(AuxiliaryModelPurpose purpose, ModelChoice choice, ModelChoice? expected = null) {
    ArgumentNullException.ThrowIfNull(choice);
    if (!Enum.IsDefined(purpose))
      throw new ArgumentOutOfRangeException(nameof(purpose));
    choice.Validate();
    store.Preferences.Update(preferences => {
      if (expected is not null && preferences.ModelChoices.ChoiceFor(purpose) != expected)
        throw new PreferenceChangedException();
      return preferences with { ModelChoices = preferences.ModelChoices.WithChoice(purpose, choice) };
    });
  }

  public void SetBucketModels(ModelBucket bucket, IReadOnlyList<ConfiguredModel> models,
      IReadOnlyList<ConfiguredModel>? expected = null) {
    ArgumentNullException.ThrowIfNull(models);
    if (!Enum.IsDefined(bucket))
      throw new ArgumentOutOfRangeException(nameof(bucket));

    ConfiguredModel[] savedModels = models.ToArray();
    var seen = new HashSet<(Guid ConnectionId, string ModelId)>();
    foreach (ConfiguredModel model in savedModels) {
      ArgumentNullException.ThrowIfNull(model);
      model.Validate();
      if (!seen.Add((model.ConnectionId, model.ModelId)))
        throw new ArgumentException("Bucket provider/model pairs must be unique.", nameof(models));
    }

    store.Preferences.Update(preferences => {
      AuxiliaryModelPreferences choices = preferences.ModelChoices;
      if (expected is not null && !choices.ModelsFor(bucket).SequenceEqual(expected))
        throw new PreferenceChangedException();
      return preferences with { ModelChoices = choices.WithBucketModels(bucket, savedModels) };
    });
  }

  public void SetModelFavorites(IReadOnlyList<ModelFavorite> favorites) {
    ArgumentNullException.ThrowIfNull(favorites);
    ModelFavorite[] savedFavorites = favorites.ToArray();
    var seen = new HashSet<ModelFavorite>();
    foreach (ModelFavorite favorite in savedFavorites) {
      if (favorite is null || favorite.ConnectionId == Guid.Empty || string.IsNullOrWhiteSpace(favorite.ModelId))
        throw new ArgumentException("Favorites must have a connection ID and a nonempty model ID.", nameof(favorites));
      if (!seen.Add(favorite))
        throw new ArgumentException("Favorite connection/model pairs must be unique.", nameof(favorites));
    }
    store.Preferences.Update(preferences => preferences with { ModelFavorites = savedFavorites });
  }

  public void SetHiddenModels(IReadOnlyList<ModelIdentity> models, bool hidden) {
    ArgumentNullException.ThrowIfNull(models);
    ModelIdentity[] savedModels = models.ToArray();
    foreach (ModelIdentity model in savedModels) {
      if (model is null || model.ConnectionId == Guid.Empty || !ModelChoice.IsValidModelId(model.ModelId))
        throw new ArgumentException("Hidden models must have a valid connection ID and model ID.", nameof(models));
    }

    store.Preferences.Update(preferences => {
      ModelIdentity[] result = hidden
          ? preferences.HiddenModels.Union(savedModels).ToArray()
          : preferences.HiddenModels.Except(savedModels).ToArray();
      return result.Length == preferences.HiddenModels.Count
          ? preferences : preferences with { HiddenModels = result };
    });
  }

  internal BucketAssignment[] SuggestBuckets(ProviderModelCatalog catalog) =>
      Suggestions(store.Preferences.Read().ModelChoices, catalog);

  internal bool ConfirmBuckets(ProviderConnection connection, ProviderModelCatalog catalog,
      IReadOnlyList<BucketAssignment> assignments) {
    bool confirmed = false;
    store.Preferences.Update(preferences => {
      BucketAssignment[] current = Suggestions(preferences.ModelChoices, catalog);
      if (!current.SequenceEqual(assignments))
        return preferences;
      confirmed = true;
      if (assignments.Count == 0)
        return preferences;
      AuxiliaryModelPreferences choices = preferences.ModelChoices;
      foreach (BucketAssignment assignment in assignments)
        choices = choices.WithBucketModels(assignment.Bucket, [new(connection.Id, assignment.ModelId)]);
      return preferences with { ModelChoices = choices };
    });
    return confirmed;
  }

  private static BucketAssignment[] Suggestions(AuxiliaryModelPreferences choices, ProviderModelCatalog catalog) =>
      Enum.GetValues<ModelBucket>().Where(bucket => choices.ModelsFor(bucket).Count == 0)
          .Select(bucket => (Bucket: bucket, Model: BucketModelSuggestion.FindLatest(bucket, catalog)))
          .Where(item => item.Model is not null)
          .Select(item => new BucketAssignment(item.Bucket, item.Model!.Id)).ToArray();

  public void SetMaxSubagentDepth(int maxSubagentDepth, int? expected = null) {
    ArgumentOutOfRangeException.ThrowIfNegative(maxSubagentDepth);
    store.Preferences.Update(preferences => {
      if (expected is not null && preferences.MaxSubagentDepth != expected)
        throw new PreferenceChangedException();
      return preferences with { MaxSubagentDepth = maxSubagentDepth };
    });
  }

  public void SetSubagentProviders(IReadOnlyList<Guid>? connectionIds) {
    Guid[]? savedIds = NormalizeSubagentProviders(connectionIds);
    store.Preferences.Update(preferences => preferences with { SubagentProviderConnectionIds = savedIds });
  }

  public void SetProtectedItems(ProtectedResourceCategory category, IReadOnlyList<string> items) {
    ArgumentNullException.ThrowIfNull(items);
    if (!Enum.IsDefined(category))
      throw new ArgumentOutOfRangeException(nameof(category));
    if (items.Any(item => string.IsNullOrWhiteSpace(item) || item.Any(char.IsControl)))
      throw new ArgumentException("Protected item identities must be nonempty and contain no control characters.", nameof(items));
    if (items.Distinct(StringComparer.Ordinal).Count() != items.Count)
      throw new ArgumentException("Protected item identities must be unique.", nameof(items));

    string[] savedItems = items.ToArray();
    store.Preferences.Update(preferences => preferences with {
      ProtectedResources = preferences.ProtectedResources.WithCategory(category, savedItems)
    });
  }

  public void SetSourceIgnores(SourceIgnoreRules rules) {
    ArgumentNullException.ThrowIfNull(rules);
    SourceIgnoreRules normalized = rules.Normalize();
    store.Preferences.Update(preferences => preferences with { SourceIgnores = normalized });
  }

  public void SetSourceIgnores(string category, string[] paths, string[] filenames, string[]? includes, SourceIgnoreRules expected) {
    ArgumentNullException.ThrowIfNull(expected);
    ArgumentNullException.ThrowIfNull(paths);
    ArgumentNullException.ThrowIfNull(filenames);
    if (category is not ("instructions" or "skills"))
      throw new ArgumentException("Source category must be 'instructions' or 'skills'.", nameof(category));

    SourceIgnoreRules normalized = new SourceIgnoreRules {
      Instructions = category == "instructions" ? paths : [],
      Skills = category == "skills" ? paths : [],
      InstructionIncludes = category == "instructions" ? includes ?? [] : [],
      SkillIncludes = category == "skills" ? includes ?? [] : [],
      Filenames = filenames
    }.Normalize();
    UpdateSourceIgnores(current => {
      if (category == "skills") {
        if (!current.Skills.SequenceEqual(expected.Skills) || !current.SkillIncludes.SequenceEqual(expected.SkillIncludes))
          throw new PreferenceChangedException();
        return current with { Skills = normalized.Skills, SkillIncludes = normalized.SkillIncludes };
      }
      if (!current.Instructions.SequenceEqual(expected.Instructions) || !current.InstructionIncludes.SequenceEqual(expected.InstructionIncludes)
          || !current.Filenames.SequenceEqual(expected.Filenames))
        throw new PreferenceChangedException();
      return current with { Instructions = normalized.Instructions, InstructionIncludes = normalized.InstructionIncludes,
          Filenames = normalized.Filenames };
    });
  }

  internal UserPreferences SetSourceSelection(string path, string kind, bool included) {
    if (kind is not ("directory" or "instructions" or "skills"))
      throw new ArgumentException("Source kind must be 'directory', 'instructions', or 'skills'.", nameof(kind));
    string normalized = SourceIgnoreRules.NormalizePath(path);
    return UpdateSourceIgnores(rules => {
      if (kind != "skills")
        rules = rules.WithPathSelection(normalized, skill: false, included);
      if (kind != "instructions")
        rules = rules.WithPathSelection(normalized, skill: true, included);
      return rules;
    });
  }

  internal UserPreferences SetSourceFilenameIgnored(string filename, bool ignored) {
    string normalized = SourceIgnoreRules.NormalizeFilename(filename);
    return UpdateSourceIgnores(rules => rules.WithFilenameIgnore(normalized, ignored));
  }

  internal UserPreferences RemoveSourcePathRule(string path, string kind, string rule) {
    if (kind is not ("instructions" or "skills"))
      throw new ArgumentException("Source kind must be 'instructions' or 'skills'.", nameof(kind));
    if (rule is not ("include" or "exclude"))
      throw new ArgumentException("Path rule must be 'include' or 'exclude'.", nameof(rule));
    string normalized = SourceIgnoreRules.NormalizePath(path);
    return UpdateSourceIgnores(rules => rules.WithoutPathRule(normalized, skill: kind == "skills", include: rule == "include"));
  }

  private UserPreferences UpdateSourceIgnores(Func<SourceIgnoreRules, SourceIgnoreRules> update) =>
      WithWorkingDirectoryFallback(store.Preferences.Update(preferences => {
        SourceIgnoreRules updated = update(preferences.SourceIgnores);
        return ReferenceEquals(updated, preferences.SourceIgnores) ? preferences : preferences with { SourceIgnores = updated };
      }));

  internal static Guid[]? NormalizeSubagentProviders(IReadOnlyList<Guid>? ids) {
    if (ids is null)
      return null;

    Guid[] savedIds = ids.ToArray();
    if (savedIds.Contains(Guid.Empty))
      throw new ArgumentException("Subagent provider connection IDs cannot be empty.", nameof(ids));
    if (savedIds.ToHashSet().Count != savedIds.Length)
      throw new ArgumentException("Subagent provider connection IDs must be unique.", nameof(ids));
    return savedIds;
  }

  internal static string NormalizeWorkingDirectory(string path) {
    string normalized = NormalizeWorkingDirectoryPath(path);
    if (!Directory.Exists(normalized))
      throw InvalidWorkingDirectory();
    return normalized;
  }

  // Replay compares the original path without requiring the directory to still exist.
  internal static string NormalizeWorkingDirectoryPath(string path) {
    if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
      throw InvalidWorkingDirectory();

    string normalized;
    try {
      normalized = Path.GetFullPath(path);
      string root = Path.GetPathRoot(normalized)!;
      while (normalized.Length > root.Length && Path.EndsInDirectorySeparator(normalized))
        normalized = Path.TrimEndingDirectorySeparator(normalized);
    } catch (Exception failure) when (failure is ArgumentException or NotSupportedException or PathTooLongException) {
      throw InvalidWorkingDirectory();
    }

    return normalized;
  }

  private static ArgumentException InvalidWorkingDirectory() =>
      new("Working directory must be an existing, fully qualified directory.");
}
