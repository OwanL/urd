using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Urd.Backend.Tests.Support;
using Urd.Core.Sessions;
using Urd.Server;
using Xunit;
using static Urd.Backend.Tests.Support.HttpTest;

namespace Urd.Backend.Tests.Hosting;

public sealed class SubmissionRoutesTests {
  [Theory]
  [InlineData("message-submissions")]
  [InlineData("prompt-queue")]
  public async Task OnlyInvalidSubmissionsAreBadRequests(string route) {
    using var database = new TemporaryDatabase();
    using var store = TestStore.Open(database);
    await using var sessions = new SessionManager(store, _ => new FakeChatClient(), [], Path.GetDirectoryName(database.Path)!);
    var session = await sessions.CreatePrimaryAsync();
    var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
    builder.WebHost.UseKestrelCore().ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
    builder.Services.AddRouting();
    await using var app = builder.Build();
    // Fail after the real handler commits, inside the route group's exception filter.
    app.MapSessions(sessions).AddEndpointFilter(async (context, next) => {
      object? result = await next(context);
      if (context.HttpContext.Request.Method == "POST" && result is IStatusCodeHttpResult { StatusCode: 200 }) {
        if (context.HttpContext.Request.Headers.ContainsKey("Fail-Json"))
          throw new JsonException();
        throw new ArgumentException("Injected after commit.");
      }
      return result;
    });
    await app.StartAsync();
    using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false }) {
      BaseAddress = new Uri(app.Urls.Single()), Timeout = TestAsync.TestTimeout
    };
    string path = $"/api/sessions/{session.Id}/{route}";
    var submission = new UserMessageSubmission(Guid.NewGuid(), 0, "send", TestLlmSelection.Default);
    await InvalidAsync(JsonBody("{"));
    await InvalidAsync(JsonContent.Create(submission with { LlmSelection = null }));
    await InvalidAsync(JsonContent.Create(submission with {
      LlmSelection = TestLlmSelection.Default with { ContextWindow = 0 }
    }));
    await InvalidAsync(JsonContent.Create(submission with {
      LlmSelection = TestLlmSelection.Default with { SupportsImages = true }, ImageIds = [Guid.NewGuid()]
    }));
    if (route == "prompt-queue")
      await InvalidAsync(JsonContent.Create(submission with { Text = " " }));

    var statuses = new List<HttpStatusCode>();
    foreach (bool failJson in new[] { false, true }) {
      if (failJson)
        client.DefaultRequestHeaders.Add("Fail-Json", "true");
      submission = submission with { SubmissionId = Guid.NewGuid() };
      using var response = await client.PostAsJsonAsync(path, submission);
      string receipt = $"{path}/{submission.SubmissionId}";
      var retained = route == "prompt-queue"
          ? (await client.GetFromJsonAsync<PromptQueueReceipt>(receipt))!.Submission
          : (await client.GetFromJsonAsync<UserMessageReceipt>(receipt))!.Submission;
      Assert.Equal(submission, retained);
      statuses.Add(response.StatusCode);
    }
    Assert.All(statuses, status => Assert.Equal(HttpStatusCode.InternalServerError, status));

    async Task InvalidAsync(HttpContent body) {
      using var response = await RequestAsync(client, HttpMethod.Post, path, body);
      Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
      using var missing = await client.GetAsync($"{path}/{submission.SubmissionId}");
      if (route == "prompt-queue")
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
      else {
        Assert.Equal(HttpStatusCode.OK, missing.StatusCode);
        Assert.Equal("null", await missing.Content.ReadAsStringAsync());
      }
    }
  }
}
