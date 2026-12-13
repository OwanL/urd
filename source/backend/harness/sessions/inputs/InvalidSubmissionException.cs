namespace Urd.Core.Sessions;

// A validation failure before a new submission is recorded, not an ambiguous admission failure.
internal sealed class InvalidSubmissionException : ArgumentException {
  internal InvalidSubmissionException(string message, string? parameter = null) : base(message, parameter) { }

  internal InvalidSubmissionException(ArgumentException cause) : base(cause.Message, cause) { }
}
