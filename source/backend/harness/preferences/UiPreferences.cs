namespace Urd.Core.Preferences;

// Null means the user has not made an explicit choice.
public sealed record UiPreferences(bool? AlwaysAnimate = null, bool? AttentionSounds = null);
