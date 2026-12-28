namespace Urd.Core.Providers;

// A device grant has its own expiry and finishes without a loopback callback.
internal interface IDeviceAuthentication {
  bool IsExpired(DateTimeOffset expiresAt);
  Task<ProviderDeviceFlow> BeginAsync(CancellationToken cancellationToken);
  Task<ProviderAuthentication?> CompleteAsync(ProviderDeviceFlow flow, ProviderRegistration? registration,
      CancellationToken cancellationToken);
}
