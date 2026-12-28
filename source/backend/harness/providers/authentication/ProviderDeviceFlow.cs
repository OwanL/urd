namespace Urd.Core.Providers;

// Only the user code goes to the browser; the device code is an OAuth credential.
internal sealed record ProviderDeviceFlow(string DeviceCode, string UserCode, Uri VerificationUrl,
    DateTimeOffset ExpiresAt, DateTimeOffset FirstPollAt, int IntervalSeconds) {
  public override string ToString() => "[provider device flow]";
}
