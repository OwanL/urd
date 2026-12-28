using System.Net;
using System.Text.Json;

namespace Urd.Core.Providers;

// A point-in-time account read, separate from Urd's token ledger and reference prices.
internal sealed record OpenCodeGoUsage(OpenCodeGoLimit Rolling, OpenCodeGoLimit Weekly, OpenCodeGoLimit Monthly) {
  internal static async Task<OpenCodeGoUsage> ReadAsync(HttpClient client, ProviderState state, CancellationToken token) {
    if (!state.Connection.IsOpenCodeGo)
      throw new ProviderOperationException(ProviderFailure.ConnectionChanged);
    using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(OpenCodeGoRequest.AccountEndpoint, "usage"));
    request.Headers.Authorization = new("Bearer", ProviderSdkAuthentication.BearerToken(state.Connection, state.Credentials));
    if (state.Credentials?.OpenCodeOrgId is { } orgId)
      request.Headers.Add("x-org-id", orgId);
    request.Headers.UserAgent.ParseAdd(OpenCodeGoRequest.UserAgent);
    try {
      using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
      if (!response.IsSuccessStatusCode)
        throw new ProviderOperationException(response.StatusCode switch {
          HttpStatusCode.Unauthorized => ProviderFailure.AuthenticationRequired,
          HttpStatusCode.Forbidden => ProviderFailure.PlanAccessDenied,
          HttpStatusCode.TooManyRequests => ProviderFailure.RateLimited,
          _ => ProviderFailure.ProviderUnavailable
        });
      await response.Content.LoadIntoBufferAsync(16 * 1024, token);
      using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token),
          new JsonDocumentOptions { AllowDuplicateProperties = false });
      JsonElement usage = document.RootElement.GetProperty("usage");
      return new(ReadLimit(usage, "rolling"), ReadLimit(usage, "weekly"), ReadLimit(usage, "monthly"));
    } catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException or FormatException) {
      throw new ProviderOperationException(ProviderFailure.InvalidProviderResponse);
    } catch (Exception error) when (error is HttpRequestException or IOException) {
      throw new ProviderOperationException(ProviderFailure.ProviderUnavailable);
    }
  }

  private static OpenCodeGoLimit ReadLimit(JsonElement usage, string name) {
    JsonElement meter = usage.GetProperty(name);
    string? status = meter.GetProperty("status").GetString();
    int percent = meter.GetProperty("percent").GetInt32();
    if (status is not ("ok" or "rate-limited") || percent is < 0 or > 100) throw new JsonException();
    return new(status, percent, meter.GetProperty("resetsAt").GetDateTimeOffset());
  }
}

internal sealed record OpenCodeGoLimit(string Status, int Percent, DateTimeOffset ResetsAt);
