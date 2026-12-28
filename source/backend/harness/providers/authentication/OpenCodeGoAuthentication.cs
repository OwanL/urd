using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Urd.Core.Providers;

// Borrows the manager's redirect-disabled transport. Never follow links from the device response.
internal sealed class OpenCodeGoAuthentication(HttpClient client, TimeProvider? clock = null) : IDeviceAuthentication {
  internal const string ClientId = "urd";
  private static readonly Uri consoleEndpoint = new("https://opencode.ai/console/");
  private static readonly Uri tokenEndpoint = new(consoleEndpoint, "auth/device/token");
  private const int MaximumDeviceSeconds = 900;
  private readonly TimeProvider time = clock ?? TimeProvider.System;

  public bool IsExpired(DateTimeOffset expiresAt) => time.GetUtcNow() >= expiresAt;

  public async Task<ProviderDeviceFlow> BeginAsync(CancellationToken cancellationToken) {
    DateTimeOffset start = time.GetUtcNow();
    using var request = Post(new(consoleEndpoint, "auth/device/code"), new { client_id = ClientId, supports_org_scope = true });
    JsonElement device = await SendAsync(request, cancellationToken);
    string secret = Required(device, "device_code");
    string code = Required(device, "user_code");
    if (code == secret || code.Length > 32 || !code.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') ||
        Text(device, "verification_uri") is not ("/console/device" or "https://opencode.ai/console/device"))
      throw InvalidResponse();
    var link = new Uri(consoleEndpoint, $"device?user_code={code}&client_id={ClientId}");
    int interval = device.TryGetProperty("interval", out _) ? Seconds(device, "interval") : 5;
    return new(secret, code, link, start.AddSeconds(Math.Min(MaximumDeviceSeconds, Seconds(device, "expires_in"))),
        time.GetUtcNow().AddSeconds(Math.Min(MaximumDeviceSeconds, interval)), interval);
  }

  public async Task<ProviderAuthentication?> CompleteAsync(ProviderDeviceFlow flow,
      ProviderRegistration? registration, CancellationToken cancellationToken) {
    cancellationToken.ThrowIfCancellationRequested();
    TimeSpan remaining = flow.ExpiresAt - time.GetUtcNow();
    if (remaining <= TimeSpan.Zero)
      return null;
    using var expiry = new CancellationTokenSource(remaining, time);
    using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, expiry.Token);
    CancellationToken token = lifetime.Token;
    try {
      long interval = flow.IntervalSeconds;
      DateTimeOffset next = flow.FirstPollAt;
      while (!IsExpired(flow.ExpiresAt)) {
        TimeSpan delay = (next < flow.ExpiresAt ? next : flow.ExpiresAt) - time.GetUtcNow();
        if (delay > TimeSpan.Zero)
          await Task.Delay(delay, time, token);
        token.ThrowIfCancellationRequested();
        if (IsExpired(flow.ExpiresAt))
          return null;
        using var request = Post(tokenEndpoint, new {
          grant_type = "urn:ietf:params:oauth:grant-type:device_code", device_code = flow.DeviceCode, client_id = ClientId
        });
        JsonElement result = await SendAsync(request, token);
        switch (Text(result, "error")) {
          case null: return await BindGrantAsync(result, registration, token);
          case "expired_token": return null;
          case "authorization_pending": break;
          case "slow_down": interval += 5; break;
          default: throw new ProviderOperationException(ProviderFailure.SignInRejected);
        }
        next = time.GetUtcNow().AddSeconds(Math.Min(interval, MaximumDeviceSeconds));
      }
      return null;
    } catch (OperationCanceledException) when (expiry.IsCancellationRequested && !cancellationToken.IsCancellationRequested) {
      return null;
    }
  }

  private async Task<ProviderAuthentication> BindGrantAsync(JsonElement result, ProviderRegistration? registration,
      CancellationToken token) {
    try {
      ProviderCredentials credentials = Grant(result);
      ProviderRegistration account = await AccountAsync(credentials, token);
      token.ThrowIfCancellationRequested();
      if (registration is not null && registration.Subject != account.Subject)
        throw new ProviderOperationException(ProviderFailure.SignInRejected);
      return new(account, credentials);
    } catch {
      // Console may already have granted a session even when its workspace or account is wrong.
      if (result.TryGetProperty("refresh_token", out var refresh) && refresh.ValueKind == JsonValueKind.String)
        await RevokeAsync(refresh.GetString(), CancellationToken.None);
      throw;
    }
  }

  private async Task<ProviderRegistration> AccountAsync(ProviderCredentials credentials, CancellationToken token) {
    using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(consoleEndpoint, "api/user"));
    request.Headers.Authorization = new("Bearer", credentials.AccessToken);
    JsonElement account = await SendAsync(request, token);
    string id = Required(account, "id");
    string email = Required(account, "email");
    if (!IsId(id) || email.Length > 320 || !email.Contains('@'))
      throw InvalidResponse();
    return new(ClientId, $"{id}:{credentials.OpenCodeOrgId}", email);
  }

  internal static bool HasGrant(ProviderRegistration? registration, ProviderCredentials credentials) =>
      registration is { ClientId: ClientId } && IsId(credentials.OpenCodeOrgId) &&
      registration.Subject.EndsWith(":" + credentials.OpenCodeOrgId, StringComparison.Ordinal) &&
      IsToken(credentials.AccessToken) && IsToken(credentials.RefreshToken) && credentials.ExpiresAt is not null;

  internal async Task<ProviderCredentials> RefreshAsync(ProviderRegistration registration, ProviderCredentials credentials,
      CancellationToken cancellationToken) {
    cancellationToken.ThrowIfCancellationRequested();
    var signedOut = credentials with { RequiresSignIn = true };
    if (credentials.RequiresSignIn || !HasGrant(registration, credentials))
      return signedOut;
    using var request = Post(tokenEndpoint, new {
      grant_type = "refresh_token", refresh_token = credentials.RefreshToken, client_id = ClientId
    });
    try {
      JsonElement result = await SendAsync(request, cancellationToken);
      if (Text(result, "error") is not null)
        return signedOut;
      ProviderCredentials rotated = Grant(result, credentials.OpenCodeOrgId);
      return rotated.RefreshToken == credentials.RefreshToken ? signedOut : rotated;
    } catch (ProviderOperationException) {
      // A lost or unusable reply may already have consumed this single-use refresh token.
      return signedOut;
    }
  }

  private ProviderCredentials Grant(JsonElement result, string? previousOrg = null) {
    string? org = Text(result, "org_id") ?? previousOrg;
    if (!IsId(org) || (previousOrg is not null && org != previousOrg) ||
        (Text(result, "token_type") is { } type && !type.Equals("Bearer", StringComparison.OrdinalIgnoreCase)))
      throw InvalidResponse();
    return new(null, Required(result, "access_token"), Required(result, "refresh_token"), null,
        time.GetUtcNow().AddSeconds(Seconds(result, "expires_in")), [], OpenCodeOrgId: org);
  }

  internal Task<bool> RevokeAsync(ProviderCredentials credentials, CancellationToken token) =>
      RevokeAsync(credentials.RefreshToken, token);

  private async Task<bool> RevokeAsync(string? refreshToken, CancellationToken token) {
    token.ThrowIfCancellationRequested();
    if (!IsToken(refreshToken))
      return false;
    using var request = Post(new(consoleEndpoint, "auth/oauth/revoke"), new {
      token = refreshToken, token_type_hint = "refresh_token", client_id = ClientId
    });
    try {
      await SendAsync(request, token, revoke: true);
      return true;
    } catch (Exception) when (!token.IsCancellationRequested) {
      // Best-effort cleanup must not mask a failed grant or prevent a refresh waiter from completing.
      return false;
    }
  }

  private static HttpRequestMessage Post(Uri url, object body) => new(HttpMethod.Post, url) { Content = JsonContent.Create(body) };

  private async Task<JsonElement> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken, bool revoke = false) {
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(revoke ? 5 : 30), time);
    using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
    CancellationToken token = lifetime.Token;
    request.Headers.UserAgent.ParseAdd(OpenCodeGoRequest.UserAgent);
    request.Headers.Accept.ParseAdd("application/json");
    try {
      using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
      token.ThrowIfCancellationRequested();
      if (!response.IsSuccessStatusCode && !(response.StatusCode == HttpStatusCode.BadRequest && request.RequestUri == tokenEndpoint))
        throw new ProviderOperationException(ProviderFailure.ProviderUnavailable);
      if (revoke)
        return default;
      await response.Content.LoadIntoBufferAsync(64 * 1024, token);
      JsonElement root = JsonElement.Parse(await response.Content.ReadAsByteArrayAsync(token),
          new JsonDocumentOptions { MaxDepth = 16, AllowDuplicateProperties = false });
      token.ThrowIfCancellationRequested();
      if (root.ValueKind != JsonValueKind.Object || (!response.IsSuccessStatusCode && Text(root, "error") is null))
        throw InvalidResponse();
      return root;
    } catch (JsonException) {
      throw InvalidResponse();
    } catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException) {
      cancellationToken.ThrowIfCancellationRequested();
      throw new ProviderOperationException(ProviderFailure.ProviderUnavailable);
    }
  }

  private static string? Text(JsonElement root, string field) {
    if (!root.TryGetProperty(field, out JsonElement value))
      return null;
    try {
      return value.GetString();
    } catch (InvalidOperationException) {
      throw InvalidResponse();
    }
  }

  private static bool IsId(string? value) => value is { Length: > 0 and <= 128 } &&
      value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
  private static bool IsToken(string? value) => value is { Length: > 0 and <= 16384 } && value.All(c => c is > ' ' and <= '~');
  private static string Required(JsonElement root, string field) => Text(root, field) is { } value && IsToken(value)
      ? value : throw InvalidResponse();
  private static int Seconds(JsonElement root, string field) => root.TryGetProperty(field, out JsonElement value) &&
      value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int result) && result > 0 ? result : throw InvalidResponse();
  private static ProviderOperationException InvalidResponse() => new(ProviderFailure.InvalidProviderResponse);
}
