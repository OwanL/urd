using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Urd.Backend.Tests.Support;
using Xunit;
using static Urd.Backend.Tests.Support.HttpTest;

namespace Urd.Backend.Tests.Hosting;

public sealed class UiPreferencesRoutesTests {
  [Fact]
  public async Task UiPatchesPreserveOtherPreferencesAndSurviveRestart() {
    using var database = new TemporaryDatabase();
    const string path = "/api/preferences/ui";
    await using (var server = new RunningServer(RunningServer.OptionsFor(database))) {
      await server.WaitForReadyAsync();
      using (HttpResponseMessage initial = await RequestAsync(server.Client, HttpMethod.Get, "/api/preferences"))
        AssertUi(await initial.Content.ReadFromJsonAsync<JsonElement>(), null, null);

      using (HttpResponseMessage saved = await RequestAsync(server.Client, HttpMethod.Post, path,
          JsonBody("{\"alwaysAnimate\":false}"))) {
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        AssertPrivateResponse(saved);
        JsonElement snapshot = await saved.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(snapshot.TryGetProperty("workingDirectory", out _));
        AssertUi(snapshot, false, null);
      }

      using (HttpResponseMessage saved = await RequestAsync(server.Client, HttpMethod.Post, path,
          JsonBody("{\"alwaysAnimate\":true,\"attentionSounds\":false,\"onlyIfUnset\":true}")))
        AssertUi(await saved.Content.ReadFromJsonAsync<JsonElement>(), false, false);

      foreach (string body in new[] { "{}", "null", "[]", "{", "{\"alwaysAnimate\":null}",
          "{\"onlyIfUnset\":true}", "{\"alwaysAnimate\":\"true\"}",
          "{\"attentionSounds\":1}", "{\"alwaysAnimate\":true,\"onlyIfUnset\":null}" }) {
        using HttpResponseMessage invalid = await RequestAsync(server.Client, HttpMethod.Post, path, JsonBody(body));
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        AssertPrivateResponse(invalid);
      }
      using (HttpResponseMessage current = await RequestAsync(server.Client, HttpMethod.Get, "/api/preferences"))
        AssertUi(await current.Content.ReadFromJsonAsync<JsonElement>(), false, false);

      using (HttpResponseMessage other = await RequestAsync(server.Client, HttpMethod.Post,
          "/api/preferences/subagent-depth", JsonBody("{\"maxSubagentDepth\":2}"))) {
        Assert.Equal(HttpStatusCode.OK, other.StatusCode);
        AssertUi(await other.Content.ReadFromJsonAsync<JsonElement>(), false, false);
      }
      using (HttpResponseMessage saved = await RequestAsync(server.Client, HttpMethod.Post, path,
          JsonBody("{\"attentionSounds\":true}")))
        AssertUi(await saved.Content.ReadFromJsonAsync<JsonElement>(), false, true);
    }

    await using (var reopened = new RunningServer(RunningServer.OptionsFor(database))) {
      await reopened.WaitForReadyAsync();
      using HttpResponseMessage current = await RequestAsync(reopened.Client, HttpMethod.Get, "/api/preferences");
      AssertUi(await current.Content.ReadFromJsonAsync<JsonElement>(), false, true);
    }
  }

  [Fact]
  public async Task ConcurrentPartialPatchesDoNotLoseEitherFlag() {
    using var database = new TemporaryDatabase();
    await using var server = new RunningServer(RunningServer.OptionsFor(database));
    await server.WaitForReadyAsync();
    const string path = "/api/preferences/ui";
    Task<HttpResponseMessage> first = RequestAsync(server.Client, HttpMethod.Post, path,
        JsonBody("{\"alwaysAnimate\":true,\"onlyIfUnset\":true}"));
    Task<HttpResponseMessage> second = RequestAsync(server.Client, HttpMethod.Post, path,
        JsonBody("{\"attentionSounds\":false,\"onlyIfUnset\":true}"));
    using HttpResponseMessage firstResponse = await first;
    using HttpResponseMessage secondResponse = await second;
    Assert.Equal(HttpStatusCode.OK, firstResponse.StatusCode);
    Assert.Equal(HttpStatusCode.OK, secondResponse.StatusCode);
    using HttpResponseMessage current = await RequestAsync(server.Client, HttpMethod.Get, "/api/preferences");
    AssertUi(await current.Content.ReadFromJsonAsync<JsonElement>(), true, false);
  }

  private static void AssertUi(JsonElement preferences, bool? alwaysAnimate, bool? attentionSounds) {
    JsonElement ui = preferences.GetProperty("ui");
    Assert.Equal(alwaysAnimate, BooleanOrNull(ui.GetProperty("alwaysAnimate")));
    Assert.Equal(attentionSounds, BooleanOrNull(ui.GetProperty("attentionSounds")));
  }

  private static bool? BooleanOrNull(JsonElement value) =>
      value.ValueKind == JsonValueKind.Null ? null : value.GetBoolean();
}
