namespace Urd.Core.Security;

public enum ProfileSecretFailure {
  Unavailable,
  MissingKey,
  InvalidData
}

public sealed class ProfileSecretException : Exception {
  public ProfileSecretException(ProfileSecretFailure failure) : base(MessageFor(failure)) {
    Failure = failure;
  }

  public ProfileSecretFailure Failure { get; }

  private static string MessageFor(ProfileSecretFailure failure) => failure switch {
    ProfileSecretFailure.Unavailable => "Profile secret protection is unavailable.",
    ProfileSecretFailure.MissingKey => "The profile secret key is missing.",
    ProfileSecretFailure.InvalidData => "The protected profile secret is invalid.",
    _ => throw new ArgumentOutOfRangeException(nameof(failure))
  };
}
