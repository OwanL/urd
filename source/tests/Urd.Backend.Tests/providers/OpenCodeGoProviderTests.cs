using System.Net;
using System.Text;
using System.Text.Json;
using Urd.Backend.Tests.Support;
using Urd.Core.Providers;
using Urd.Core.Storage;
using Xunit;
using static Urd.Backend.Tests.Support.TestAsync;

namespace Urd.Backend.Tests.Providers;

public sealed class OpenCodeGoProviderTests {
  private const string Catalog = """{"data":[{"id":"future-model","type":"chat"},{"id":"other","type":"decision"}]}""";
  private const string Rotation = """{"access_token":"new-access","refresh_token":"rotated","expires_in":3600}""";

  [Fact]
  public async Task ApprovalDiscoversWorkspaceModelsAndUsesTheSameGrantForChatAndUsage() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestProfileSecrets.Open(database.Path);
    var clock = new ManualProviderClock();
    clock.MoveWallTime(DateTimeOffset.UtcNow - clock.GetUtcNow());
    var handler = new ControlledProviderHandler((request, _) => {
      Assert.Equal("https://opencode.ai", request.RequestUri!.GetLeftPart(UriPartial.Authority));
      string path = request.RequestUri.AbsolutePath;
      if (path.StartsWith("/inference/", StringComparison.Ordinal)) {
        Assert.Equal("Bearer access", request.Headers.Authorization?.ToString());
        Assert.Equal("org_A", Assert.Single(request.Headers.GetValues("x-org-id")));
        Assert.Equal(path.EndsWith("/completions", StringComparison.Ordinal), request.Headers.Contains("x-opencode-session"));
      }
      const string limit = """{"status":"ok","percent":12,"resetsAt":"2027-01-01T00:00:00Z"}""";
      return Task.FromResult(path switch {
        "/console/auth/device/code" => Reply("""
            {"device_code":"private","user_code":"ABCD-EFGH","interval":5,"expires_in":600,"verification_uri":"/console/device"}
            """),
        "/console/auth/device/token" => Reply("""{"access_token":"access","refresh_token":"refresh","expires_in":3600,"org_id":"org_A"}"""),
        "/console/api/user" => Reply("""{"id":"user_1","email":"user@example.org"}"""),
        "/inference/go/v1/models" => Reply(Catalog),
        "/inference/go/v1/usage" => Reply($$$"""{"usage":{"rolling":{{{limit}}},"weekly":{{{limit}}},"monthly":{{{limit}}}}}"""),
        "/inference/go/openai/v1/chat/completions" => Reply(ProviderModelStreams.ChatText("hello", "future-model"), "text/event-stream"),
        _ => throw new InvalidOperationException(path)
      });
    });
    using var manager = new ProviderManager(store, () => throw new InvalidOperationException(), handler, deviceClock: clock);
    try {
      ProviderConnection connection = await manager.AddOpenCodeGoAsync("Go");
      Guid id = connection.Id;
      Assert.Empty(await manager.ListAvailableAsync());
      ProviderSignIn attempt = await manager.BeginSignInAsync(id).WaitAsync(TestTimeout);
      Assert.Equal(attempt, await manager.BeginSignInAsync(id));
      clock.Advance(await clock.NextDelayAsync(atMost: TimeSpan.FromSeconds(5)));
      await WaitUntilAsync(async () => (await manager.GetSignInAsync(attempt.Id)).Status is not
          (ProviderSignInStatus.Pending or ProviderSignInStatus.Completing));
      var result = await manager.GetSignInAsync(attempt.Id);
      Assert.Equal(ProviderSignInStatus.Completed, result.Status);
      Assert.False(result.CatalogRefreshFailed);
      Assert.Equal(connection, Assert.Single(await manager.ListAvailableAsync()));
      Assert.Equal("user@example.org", (await manager.GetCredentialStatusAsync(id)).AccountLabel);
      Assert.Equal("future-model", Assert.Single((await manager.GetModelCatalogAsync(id)).Models).Id);
      Assert.Equal(12, (await manager.GetOpenCodeGoUsageAsync(id, default)).Rolling.Percent);
      await manager.TestModelAsync(id, "future-model").WaitAsync(TestTimeout);
      Assert.Equal(6, handler.Requests.Count);
      var other = connection with { Endpoint = new("https://other.invalid/") };
      Assert.Throws<ProviderOperationException>(() => ProviderSdkAuthentication.Create(other, store.Providers.Get(id).Credentials));
    } finally {
      await manager.ShutdownAsync().WaitAsync(TestTimeout);
    }
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task ReauthorizationRevokesOnlyTheGrantNotKeptByTheProfile(bool changeGeneration) {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestProfileSecrets.Open(database.Path);
    var clock = new ManualProviderClock();
    clock.MoveWallTime(DateTimeOffset.UtcNow - clock.GetUtcNow());
    var revoked = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
    var handler = new ControlledProviderHandler(async (request, token) => {
      switch (request.RequestUri!.AbsolutePath) {
        case "/console/auth/device/code":
          return Reply("""{"device_code":"secret","user_code":"CODE","expires_in":600,"verification_uri":"/console/device"}""");
        case "/console/auth/device/token":
          return Reply("""{"access_token":"access","refresh_token":"new","expires_in":3600,"org_id":"org_A"}""");
        case "/console/api/user": return Reply("""{"id":"user_1","email":"user@example.org"}""");
        case "/inference/go/v1/models": return Reply(Catalog);
        case "/console/auth/oauth/revoke":
          var body = JsonElement.Parse(await request.Content!.ReadAsByteArrayAsync(token));
          revoked.SetResult(body.GetProperty("token").GetString());
          return new(HttpStatusCode.NoContent);
        default: throw new InvalidOperationException();
      }
    });
    using var manager = new ProviderManager(store, () => throw new InvalidOperationException(), handler, deviceClock: clock);
    try {
      Guid id = (await manager.AddOpenCodeGoAsync("Go")).Id;
      var registration = new ProviderRegistration("urd", "user_1:org_A", "user@example.org");
      var previous = new ProviderCredentials(null, "expired", "old", null, DateTimeOffset.UnixEpoch, [], OpenCodeOrgId: "org_A");
      store.Providers.SetCredentials(id, 0, registration, previous);
      var attempt = await manager.BeginSignInAsync(id).WaitAsync(TestTimeout);
      if (changeGeneration)
        store.Providers.SetCredentials(id, 1, registration, previous);
      clock.Advance(await clock.NextDelayAsync(atMost: TimeSpan.FromSeconds(5)));
      Assert.Equal(changeGeneration ? "new" : "old", await revoked.Task.WaitAsync(TestTimeout));
      Assert.Equal(changeGeneration ? "old" : "new", store.Providers.Get(id).Credentials!.RefreshToken);
      var result = await manager.GetSignInAsync(attempt.Id);
      Assert.Equal(changeGeneration ? ProviderSignInStatus.Failed : ProviderSignInStatus.Completed, result.Status);
    } finally {
      await manager.ShutdownAsync().WaitAsync(TestTimeout);
    }
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task ConcurrentRequestsShareOneRotationAndDisconnectRevokesTheLatestGrant(bool loseResponse) {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestProfileSecrets.Open(database.Path);
    TaskCompletionSource started = Signal(), release = Signal();
    var handler = new ControlledProviderHandler(async (request, token) => {
      switch (request.RequestUri!.AbsolutePath) {
        case "/console/auth/device/token":
          started.TrySetResult();
          await release.Task.WaitAsync(token);
          if (loseResponse) throw new IOException();
          return Reply(Rotation);
        case "/inference/go/v1/models":
          Assert.Equal("Bearer new-access", request.Headers.Authorization?.ToString());
          return Reply(Catalog);
        case "/console/auth/oauth/revoke":
          var body = JsonElement.Parse(await request.Content!.ReadAsByteArrayAsync(token));
          Assert.Equal(loseResponse ? "once" : "rotated", body.GetProperty("token").GetString());
          return new(HttpStatusCode.NoContent);
        default: throw new InvalidOperationException();
      }
    });
    using var manager = new ProviderManager(store, () => throw new InvalidOperationException(), handler);
    try {
      Guid id = (await manager.AddOpenCodeGoAsync("Go")).Id;
      store.Providers.SetCredentials(id, 0, new("urd", "user_1:org_A", "user@example.org"),
          new(null, "old", "once", null, DateTimeOffset.UnixEpoch, [], OpenCodeOrgId: "org_A"));
      var catalog = manager.RefreshModelCatalogAsync(id);
      await started.Task.WaitAsync(TestTimeout);
      using var cancel = new CancellationTokenSource();
      var usage = manager.GetOpenCodeGoUsageAsync(id, cancel.Token);
      await cancel.CancelAsync();
      await Assert.ThrowsAnyAsync<OperationCanceledException>(() => usage.WaitAsync(TestTimeout));
      release.SetResult();
      if (loseResponse) {
        var failure = await Assert.ThrowsAsync<ProviderOperationException>(() => catalog.WaitAsync(TestTimeout));
        Assert.Equal(ProviderFailure.AuthenticationRequired, failure.Failure);
        Assert.True(store.Providers.Get(id).Credentials!.RequiresSignIn);
        await Assert.ThrowsAsync<ProviderOperationException>(() => manager.RefreshModelCatalogAsync(id));
      } else {
        Assert.Single((await catalog.WaitAsync(TestTimeout)).Models);
        Assert.Equal("rotated", store.Providers.Get(id).Credentials!.RefreshToken);
      }
      Assert.Single(handler.Requests, request => request.Uri.AbsolutePath == "/console/auth/device/token");
      var disconnected = await manager.DisconnectAsync(id).WaitAsync(TestTimeout);
      Assert.True(disconnected.RemoteRevocationConfirmed);
      Assert.Null(store.Providers.Get(id).Credentials);
      Assert.Equal("user_1:org_A", store.Providers.Get(id).Registration!.Subject);
    } finally {
      release.TrySetResult();
      await manager.ShutdownAsync().WaitAsync(TestTimeout);
    }
  }

  [Fact]
  public async Task RotationSupersededBySignInRevokesTheOrphanWithoutChangingTheNewGrant() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestProfileSecrets.Open(database.Path);
    var registration = new ProviderRegistration("urd", "user_1:org_A", "user@example.org");
    var expired = new ProviderCredentials(null, "expired", "once", null, DateTimeOffset.UnixEpoch, [], OpenCodeOrgId: "org_A");
    Guid id = Guid.NewGuid();
    store.Providers.Add(new(id, "Go", ProviderRoute.OpenCodeGo, LlmApi.OpenAIChatCompletions,
        OpenCodeGoRequest.InferenceEndpoint, AuthenticationMethod.OAuth));
    store.Providers.SetCredentials(id, 0, registration, expired);
    var revoked = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
    var handler = new ControlledProviderHandler(async (request, token) => {
      if (request.RequestUri!.AbsolutePath == "/console/auth/device/token") {
        store.Providers.SetCredentials(id, 1, registration, expired with { RefreshToken = "replacement" });
        return Reply(Rotation);
      }
      Assert.Equal("/console/auth/oauth/revoke", request.RequestUri.AbsolutePath);
      var body = JsonElement.Parse(await request.Content!.ReadAsByteArrayAsync(token));
      revoked.SetResult(body.GetProperty("token").GetString());
      return new(HttpStatusCode.NoContent);
    });
    using var manager = new ProviderManager(store, () => throw new InvalidOperationException(), handler);
    try {
      var failure = await Assert.ThrowsAsync<ProviderOperationException>(() => manager.GetOpenCodeGoUsageAsync(id, default));
      Assert.Equal(ProviderFailure.ConnectionChanged, failure.Failure);
      Assert.Equal("rotated", await revoked.Task.WaitAsync(TestTimeout));
      Assert.Equal("replacement", store.Providers.Get(id).Credentials!.RefreshToken);
    } finally {
      await manager.ShutdownAsync().WaitAsync(TestTimeout);
    }
  }

  private static HttpResponseMessage Reply(string text, string type = "application/json") => new(HttpStatusCode.OK) {
    Content = new StringContent(text, Encoding.UTF8, type)
  };
}
