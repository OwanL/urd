using System.Net;
using System.Text.Json;
using Urd.Backend.Tests.Support;
using Xunit;
using static Urd.Backend.Tests.Support.HttpTest;

namespace Urd.Backend.Tests.Hosting;

public sealed class UiPreferencesRoutesTests {
  [Fact]
  public async Task PartialPatchesRejectInvalidFlagsAndSurviveConcurrentUpdatesAndRestart() {
    using var database = new TemporaryDatabase();
    var options = RunningServer.OptionsFor(database);
    await using (var server = new RunningServer(options)) {
      await server.WaitForReadyAsync();
      const string path = "/api/preferences/ui";
      HttpClient client = server.Client;
      Task<JsonElement> PatchAsync(string body) => ReadJsonAsync<JsonElement>(client, HttpMethod.Post, path, JsonBody(body));

      AssertUi(await GetJsonAsync(client, "/api/preferences"), null, null);
      JsonElement saved = await PatchAsync("""{"alwaysAnimate":false}""");
      Assert.True(saved.TryGetProperty("workingDirectory", out _));
      AssertUi(saved, false, null);
      AssertUi(await PatchAsync("""{"attentionSounds":true}"""), false, true);

      foreach (string body in new[] { "{}", "null", "[]", "{", "{\"alwaysAnimate\":null}",
          "{\"alwaysAnimate\":\"true\"}", "{\"attentionSounds\":1}" })
        await AssertStatusAsync(client, HttpMethod.Post, path, HttpStatusCode.BadRequest, JsonBody(body));
      AssertUi(await GetJsonAsync(client, "/api/preferences"), false, true);

      await Task.WhenAll(PatchAsync("""{"alwaysAnimate":true}"""), PatchAsync("""{"attentionSounds":false}"""));
      AssertUi(await GetJsonAsync(client, "/api/preferences"), true, false);
    }

    await using var reopened = new RunningServer(options);
    await reopened.WaitForReadyAsync();
    AssertUi(await GetJsonAsync(reopened.Client, "/api/preferences"), true, false);
  }

  private static void AssertUi(JsonElement preferences, bool? alwaysAnimate, bool? attentionSounds) {
    JsonElement ui = preferences.GetProperty("ui");
    Assert.Equal(alwaysAnimate, ui.GetProperty("alwaysAnimate").Deserialize<bool?>());
    Assert.Equal(attentionSounds, ui.GetProperty("attentionSounds").Deserialize<bool?>());
  }
}
