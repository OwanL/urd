using System.Net;
using System.Text.Json;
using Urd.Backend.Tests.Support;
using Urd.Core.Providers;
using Xunit;
using static Urd.Backend.Tests.Support.TestAsync;

namespace Urd.Backend.Tests.Providers;

public sealed class OpenCodeGoAuthenticationTests {
  private const string Grant = """{"access_token":"access","refresh_token":"rotated","expires_in":600,"org_id":"org_1"}""";
  private static readonly ProviderRegistration registration = new("urd", "user_1:org_1", "old@example.org");
  private static readonly ProviderCredentials credentials = new(null, "old", "single-use", null, DateTimeOffset.UnixEpoch, [], OpenCodeOrgId: "org_1");

  [Fact]
  public async Task DeviceFlowBuildsItsOwnLinkBacksOffAndBindsTheMemberAndWorkspace() {
    var clock = new ManualProviderClock();
    int polls = 0;
    using var client = new HttpClient(new Handler((request, body) => {
      switch (request.RequestUri!.AbsolutePath) {
        case "/console/auth/device/code":
          Assert.True(body.GetProperty("supports_org_scope").GetBoolean());
          return Json("""
              {"device_code":"secret","user_code":"ABCD-EFGH","interval":2,"expires_in":60,
               "verification_uri":"/console/device","verification_uri_complete":"https://example.invalid/secret"}
              """);
        case "/console/auth/device/token":
          Assert.Equal("secret", body.GetProperty("device_code").GetString());
          Assert.Equal("urn:ietf:params:oauth:grant-type:device_code", body.GetProperty("grant_type").GetString());
          return ++polls switch {
            1 => Json("""{"error":"authorization_pending"}""", HttpStatusCode.BadRequest),
            2 => Json("""{"error":"slow_down"}""", HttpStatusCode.BadRequest),
            _ => Json(Grant)
          };
        default:
          Assert.Equal("/console/api/user", request.RequestUri.AbsolutePath);
          Assert.Equal(HttpMethod.Get, request.Method);
          Assert.Equal("Bearer access", request.Headers.Authorization!.ToString());
          return Json("""{"id":"user_1","email":"new@example.org"}""");
      }
    }));
    var auth = new OpenCodeGoAuthentication(client, clock);
    ProviderDeviceFlow flow = await auth.BeginAsync(CancellationToken.None);
    Assert.Equal("https://opencode.ai/console/device?user_code=ABCD-EFGH&client_id=urd", flow.VerificationUrl.AbsoluteUri);
    Task<ProviderAuthentication?> completion = auth.CompleteAsync(flow, registration, CancellationToken.None);
    Assert.Equal(0, polls);
    foreach (int seconds in new[] { 2, 2, 7 }) {
      TimeSpan expected = TimeSpan.FromSeconds(seconds);
      Assert.Equal(expected, await clock.NextDelayAsync(atMost: expected));
      clock.Advance(expected);
    }
    ProviderAuthentication? result = await completion.WaitAsync(TestTimeout);
    Assert.NotNull(result);
    Assert.Equal(registration with { Email = "new@example.org" }, result.Registration);
    Assert.True(OpenCodeGoAuthentication.HasGrant(result.Registration, result.Credentials));
    Assert.False(OpenCodeGoAuthentication.HasGrant(registration with { Subject = "user_1:org_2" }, result.Credentials));
    Assert.False(OpenCodeGoAuthentication.HasGrant(registration with { ClientId = "other" }, result.Credentials));
    Assert.Equal("org_1", result.Credentials.OpenCodeOrgId);
    Assert.Equal(clock.GetUtcNow().AddSeconds(600), result.Credentials.ExpiresAt);
  }

  [Theory]
  [InlineData("user_2:org_1", Grant)]
  [InlineData("user_1:org_2", Grant)]
  [InlineData("user_1:org_1", """{"access_token":"access","refresh_token":"refresh","expires_in":60}""")]
  [InlineData("user_1:org_1", """{"access_token":"access","refresh_token":"refresh","expires_in":60,"org_id":"bad,id"}""")]
  public async Task RejectsAccountSwitchesAndUnscopedOrUnsafeGrants(string subject, string grant) {
    int revocations = 0;
    using var client = new HttpClient(new Handler((request, _) => {
      if (request.RequestUri!.AbsolutePath == "/console/auth/oauth/revoke") {
        revocations++;
        return new(HttpStatusCode.NoContent);
      }
      return request.Method == HttpMethod.Post ? Json(grant) : Json("""{"id":"user_1","email":"new@example.org"}""");
    }));
    var auth = new OpenCodeGoAuthentication(client, new ManualProviderClock());
    var flow = new ProviderDeviceFlow("secret", "code", new Uri("https://opencode.ai/console/device"),
        DateTimeOffset.UnixEpoch.AddMinutes(1), DateTimeOffset.UnixEpoch, 2);
    var error = await Assert.ThrowsAsync<ProviderOperationException>(() =>
        auth.CompleteAsync(flow, registration with { Subject = subject }, CancellationToken.None));
    Assert.Equal(subject == registration.Subject ? ProviderFailure.InvalidProviderResponse : ProviderFailure.SignInRejected, error.Failure);
    Assert.Equal(1, revocations);
  }

  [Fact]
  public async Task ExpiryStopsPollingBeforeTheNextInterval() {
    var clock = new ManualProviderClock();
    using var client = new HttpClient(new Handler((_, _) => throw new InvalidOperationException()));
    var auth = new OpenCodeGoAuthentication(client, clock);
    var flow = new ProviderDeviceFlow("secret", "code", new Uri("https://opencode.ai/console/device"),
        clock.GetUtcNow().AddSeconds(4), clock.GetUtcNow().AddSeconds(5), 5);
    var result = auth.CompleteAsync(flow, null, CancellationToken.None);
    clock.Advance(TimeSpan.FromSeconds(4));
    Assert.Null(await result.WaitAsync(TestTimeout));
    Assert.True(auth.IsExpired(flow.ExpiresAt));
  }

  [Fact]
  public async Task RefreshPreservesOmittedWorkspaceAndRevokesOnlyTheRotatedToken() {
    using var client = new HttpClient(new Handler((request, body) => {
      if (request.RequestUri!.AbsolutePath == "/console/auth/device/token") {
        Assert.Equal("refresh_token", body.GetProperty("grant_type").GetString());
        Assert.Equal("single-use", body.GetProperty("refresh_token").GetString());
        return Json("""{"access_token":"next","refresh_token":"rotated","expires_in":600}""");
      }
      Assert.Equal("/console/auth/oauth/revoke", request.RequestUri.AbsolutePath);
      Assert.Equal("refresh_token", body.GetProperty("token_type_hint").GetString());
      Assert.Equal("rotated", body.GetProperty("token").GetString());
      return new(HttpStatusCode.NoContent);
    }));
    var auth = new OpenCodeGoAuthentication(client);
    ProviderCredentials rotated = await auth.RefreshAsync(registration, credentials, CancellationToken.None);
    Assert.False(rotated.RequiresSignIn);
    Assert.Equal("org_1", rotated.OpenCodeOrgId);
    Assert.Equal("next", rotated.AccessToken);
    Assert.True(await auth.RevokeAsync(rotated, CancellationToken.None));
  }

  [Theory]
  [InlineData(null)]
  [InlineData("""{"error":"invalid_grant"}""")]
  [InlineData("""{"access_token":"next","refresh_token":"rotated","expires_in":60,"org_id":"org_2"}""")]
  [InlineData("""{"access_token":"next","expires_in":60}""")]
  public async Task UnusableRotationDoesNotRetryTheSingleUseGrant(string? response) {
    int attempts = 0;
    using var client = new HttpClient(new Handler((_, _) => {
      attempts++;
      if (response is null)
        throw new HttpRequestException("single-use");
      return Json(response, response.Contains("invalid_grant", StringComparison.Ordinal) ? HttpStatusCode.BadRequest : HttpStatusCode.OK);
    }));
    var auth = new OpenCodeGoAuthentication(client);
    ProviderCredentials failed = await auth.RefreshAsync(registration, credentials, CancellationToken.None);
    Assert.True(failed.RequiresSignIn);
    Assert.Equal(failed, await auth.RefreshAsync(registration, failed, CancellationToken.None));
    Assert.Equal(1, attempts);
  }

  private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) => new(status) { Content = new StringContent(body) };

  private sealed class Handler(Func<HttpRequestMessage, JsonElement, HttpResponseMessage> respond) : HttpMessageHandler {
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
      Assert.Equal("https://opencode.ai", request.RequestUri!.GetLeftPart(UriPartial.Authority));
      Assert.Equal(OpenCodeGoRequest.UserAgent, request.Headers.UserAgent.ToString());
      if (request.Method == HttpMethod.Get)
        return respond(request, default);
      Assert.Equal(HttpMethod.Post, request.Method);
      Assert.Null(request.Headers.Authorization);
      Assert.Equal("application/json", request.Content!.Headers.ContentType!.MediaType);
      JsonElement body = JsonElement.Parse(await request.Content.ReadAsByteArrayAsync(cancellationToken));
      Assert.Equal("urd", body.GetProperty("client_id").GetString());
      return respond(request, body);
    }
  }
}
