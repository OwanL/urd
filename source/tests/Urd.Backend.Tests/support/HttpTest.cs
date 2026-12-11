using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Urd.Core.Sessions;
using Xunit;

namespace Urd.Backend.Tests.Support;

internal static class HttpTest {
  internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) {
    Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
  };

  internal static StringContent JsonBody(string body) => new(body, Encoding.UTF8, "application/json");

  internal static async Task<HttpResponseMessage> RequestAsync(HttpClient client, HttpMethod method, string path,
      HttpContent? content = null, bool marker = true, string? suppliedOrigin = null, bool chunked = false,
      HttpCompletionOption completionOption = HttpCompletionOption.ResponseContentRead) {
    using var request = new HttpRequestMessage(method, path) { Content = content };
    if (marker)
      request.Headers.Add("X-Urd-Client", "browser");
    if (suppliedOrigin is not null)
      request.Headers.Add("Origin", suppliedOrigin);
    if (chunked)
      request.Headers.TransferEncodingChunked = true;
    return await client.SendAsync(request, completionOption);
  }

  internal static async Task AssertStatusAsync(HttpClient client, HttpMethod method, string path,
      HttpStatusCode expected, HttpContent? content = null, bool marker = true) {
    using HttpResponseMessage response = await RequestAsync(client, method, path, content, marker);
    Assert.Equal(expected, response.StatusCode);
    AssertPrivateResponse(response);
  }

  internal static async Task<T> ReadJsonAsync<T>(HttpClient client, HttpMethod method, string path,
      HttpContent? content = null, HttpStatusCode expected = HttpStatusCode.OK) {
    using HttpResponseMessage response = await RequestAsync(client, method, path, content);
    Assert.Equal(expected, response.StatusCode);
    AssertPrivateResponse(response);
    return Assert.IsType<T>(await response.Content.ReadFromJsonAsync<T>(JsonOptions));
  }

  internal static Task<JsonElement> GetJsonAsync(HttpClient client, string path) =>
      ReadJsonAsync<JsonElement>(client, HttpMethod.Get, path);

  internal static async Task<Guid> CreateSessionAsync(HttpClient client) {
    JsonElement session = await ReadJsonAsync<JsonElement>(client, HttpMethod.Post, "/api/sessions",
        JsonBody("{}"), HttpStatusCode.Created);
    return session.GetProperty("sessionId").GetGuid();
  }

  internal static void AssertPrivateResponse(HttpResponseMessage response) {
    Assert.True(response.Headers.CacheControl?.NoStore);
    Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
    Assert.False(response.Headers.Contains("Access-Control-Allow-Methods"));
    Assert.False(response.Headers.Contains("Access-Control-Allow-Headers"));
  }

  internal static async Task<SessionSnapshot> SettledAsync(Guid executionId,
      Func<Task<SessionSnapshot>> readSnapshot) {
    using var deadline = new CancellationTokenSource(TestAsync.TestTimeout);
    SessionSnapshot snapshot = await readSnapshot().WaitAsync(deadline.Token);
    while (snapshot.LastSettlement?.ExecutionId != executionId) {
      await Task.Delay(10, deadline.Token);
      snapshot = await readSnapshot().WaitAsync(deadline.Token);
    }
    Assert.Null(snapshot.UnsettledExecutionId);
    return snapshot;
  }
}
