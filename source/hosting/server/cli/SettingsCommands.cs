using System.Globalization;
using Urd.Core.Preferences;
using Urd.Core.Sessions;
using Urd.Core.Storage;

namespace Urd.Server;

internal sealed class SettingsCommands(PreferenceManager preferences, UrdStore store, SessionManager sessions) {
  [Command("settings", "Read settings. workingDirectory is effective; savedWorkingDirectory is null when only a fallback is available.")]
  public object Read() {
    UserPreferences current = preferences.Read();
    return new {
      current.Ui.AlwaysAnimate,
      current.Ui.AttentionSounds,
      current.CompactionTriggerTokenCount,
      current.MaxSubagentDepth,
      current.WorkingDirectory,
      current.SavedWorkingDirectory,
      current.ModelChoices
    };
  }

  [Command("settings set", "Set alwaysAnimate, attentionSounds, compactionTriggerTokenCount, workingDirectory or maxSubagentDepth. " +
      "Use --expected with the saved value from settings (savedWorkingDirectory for paths). Omit for unset or default depth. " +
      "Use default to clear compactionTriggerTokenCount or workingDirectory.", ChangesProfile = true)]
  public object Set(string name, string value, string? expected = null) {
    switch (name) {
      case "alwaysAnimate" when bool.TryParse(value, out bool alwaysAnimate):
        preferences.SetUi(alwaysAnimate, null, new(AlwaysAnimate: PreviousBool(expected)));
        break;
      case "attentionSounds" when bool.TryParse(value, out bool attentionSounds):
        preferences.SetUi(null, attentionSounds, new(AttentionSounds: PreviousBool(expected)));
        break;
      case "compactionTriggerTokenCount" when value == "default":
        preferences.SetCompactionTriggerTokenCount(null, new(PreviousNumber(expected)));
        break;
      case "compactionTriggerTokenCount":
        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int count) || count <= 0)
          throw new CliException("Compaction trigger token count must be a positive integer or default.");
        preferences.SetCompactionTriggerTokenCount(count, new(PreviousNumber(expected)));
        break;
      case "workingDirectory":
        try {
          preferences.SetWorkingDirectory(value == "default" ? null : value, new(expected));
        } catch (ArgumentException) {
          throw new CliException("Working directory must be an existing, fully qualified directory.");
        }
        break;
      case "maxSubagentDepth":
        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int depth))
          throw new CliException("Maximum subagent depth must be a nonnegative integer.");
        preferences.SetMaxSubagentDepth(depth, PreviousNumber(expected) ?? UserPreferences.DefaultMaxSubagentDepth);
        break;
      case "alwaysAnimate" or "attentionSounds":
        throw new CliException($"{name} must be true or false.");
      default:
        throw new CliException("Unsupported setting. Use settings --help.");
    }

    return new { saved = true };
  }

  private static bool? PreviousBool(string? expected) {
    if (expected is null)
      return null;
    return bool.TryParse(expected, out bool value) ? value : throw new CliException("Use true or false for --expected.");
  }

  private static int? PreviousNumber(string? expected) {
    if (expected is null)
      return null;
    return int.TryParse(expected, NumberStyles.None, CultureInfo.InvariantCulture, out int value) ? value :
        throw new CliException("Use a nonnegative integer for --expected.");
  }

  [Command("settings model-choice", "Set tools, skills, instructions or title. JSON stdin: {expected, choice}. Copy expected from " +
      "settings modelChoices. Both use {bucket, connectionId, modelId}; set unused fields to null.", ChangesProfile = true)]
  public object SetModelChoice(string purpose, JsonInput<ChoiceEdit> input) {
    AuxiliaryModelPurpose parsedPurpose = ParsePurpose(purpose);
    preferences.SetModelChoice(parsedPurpose, input.Value.Choice, input.Value.Expected);
    return new { purpose = parsedPurpose, input.Value.Choice };
  }

  [Command("settings buckets", "Read the selected models for each ordered bucket.")]
  public object Buckets() {
    AuxiliaryModelPreferences models = preferences.Read().ModelChoices;
    return new { models.Small, models.Medium, models.Large };
  }

  [Command("settings bucket", "Replace small, medium or large. Copy expected from settings buckets. JSON stdin: " +
      "{\"expected\":[],\"models\":[{\"connectionId\":\"<guid>\",\"modelId\":\"<model-id>\",\"reasoningEffort\":null}]}. Order matters.", ChangesProfile = true)]
  public object SetBucketModels(string bucket, JsonInput<BucketEdit> input) {
    ModelBucket parsedBucket = ParseBucket(bucket);
    preferences.SetBucketModels(parsedBucket, input.Value.Models, input.Value.Expected);
    return new { bucket = parsedBucket, input.Value.Models };
  }

  [Command("settings sources", "Preview the saved instruction and skill selections.")]
  public Task<object> Sources(CancellationToken cancellationToken) =>
      PreferencesRoutes.ReadSourcesAsync(sessions, cancellationToken);

  [Command("settings sources preview", "Preview instructions or skills with candidate rules. JSON stdin: {\"paths\":[],\"filenames\":[],\"includes\":[]}.")]
  public Task<object> Preview(string category, JsonInput<SourceRulesRequest> input, CancellationToken cancellationToken) {
    SourceRulesRequest body = input.Value;
    if (body.Paths is null || body.Filenames is null)
      throw new CliException("Source preview requires paths and filenames arrays.");
    return PreferencesRoutes.PreviewSourcesAsync(category, body, sessions, cancellationToken);
  }

  [Command("settings sources ignore", "Replace instructions or skills rules. JSON stdin: {expected, paths, filenames, includes}. " +
      "Copy expected from the rules object in settings sources. Filenames affect instructions only.", ChangesProfile = true)]
  public object IgnoreSources(string category, JsonInput<SourceEdit> input) {
    SourceEdit body = input.Value;
    preferences.SetSourceIgnores(category, body.Paths, body.Filenames, body.Includes, body.Expected);
    return new { saved = true };
  }

  [Command("settings sources select", "Include or exclude one path. Kind: directory, instructions or skills. Included: true or false.", ChangesProfile = true)]
  public object SelectSource(string path, string kind, bool included) {
    preferences.SetSourceSelection(path, kind, included);
    return new { saved = true };
  }

  [Command("settings sources filename", "Set ignored to true or false for a supported instruction filename.", ChangesProfile = true)]
  public object SelectFilename(string filename, bool ignored) {
    preferences.SetSourceFilenameIgnored(filename, ignored);
    return new { saved = true };
  }

  [Command("onboarding status", "Read the current setup checks.")]
  public object OnboardingStatus() => SetupRoutes.Response(store.ReadSetupStatus());

  [Command("onboarding complete", "Record setup completion when the existing requirements pass.", ChangesProfile = true)]
  public object CompleteOnboarding() {
    SetupStatus status = store.CompleteSetup();
    if (!status.Completed)
      throw new CliException("Onboarding requirements are incomplete. Run onboarding status.");
    return SetupRoutes.Response(status);
  }

  internal sealed record ChoiceEdit(ModelChoice Expected, ModelChoice Choice);
  internal sealed record BucketEdit(ConfiguredModel[] Expected, ConfiguredModel[] Models);
  internal sealed record SourceEdit(SourceIgnoreRules Expected, string[] Paths, string[] Filenames, string[]? Includes = null);

  private static AuxiliaryModelPurpose ParsePurpose(string value) => value.ToLowerInvariant() switch {
    "tools" => AuxiliaryModelPurpose.Tools,
    "skills" => AuxiliaryModelPurpose.Skills,
    "instructions" => AuxiliaryModelPurpose.Instructions,
    "title" => AuxiliaryModelPurpose.Title,
    _ => throw new CliException("Purpose must be tools, skills, instructions or title.")
  };

  private static ModelBucket ParseBucket(string value) => value.ToLowerInvariant() switch {
    "small" => ModelBucket.Small,
    "medium" => ModelBucket.Medium,
    "large" => ModelBucket.Large,
    _ => throw new CliException("Bucket must be small, medium or large.")
  };
}
