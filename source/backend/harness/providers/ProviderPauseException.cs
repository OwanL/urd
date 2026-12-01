using Urd.Core.Sessions;

namespace Urd.Core.Providers;

#pragma warning disable S3871 // A drained inference signals its owning execution, not the public provider API.
internal sealed class ProviderPauseException(PauseCause cause, ProviderOperationException failure) : Exception {
  internal PauseCause Cause { get; } = cause;
  internal ProviderOperationException Failure { get; } = failure;
}
#pragma warning restore S3871
