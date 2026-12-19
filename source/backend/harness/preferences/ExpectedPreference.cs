namespace Urd.Core.Preferences;

// An expected null (an unset preference) is different from an unconditional write.
public sealed record ExpectedPreference<T>(T Value) {
  internal void Check(T current) {
    if (!EqualityComparer<T>.Default.Equals(current, Value))
      throw new PreferenceChangedException();
  }
}
