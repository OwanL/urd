namespace Urd.Core.Providers;

internal enum ProviderWaitReason {
  RetryDelay,
  ProbeInFlight,
  RecoveryCapacity,
  ManualPause
}
