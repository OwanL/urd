using System.Net;
using Urd.Backend.Tests.Support;
using Xunit;
using static Urd.Backend.Tests.Support.HttpTest;

namespace Urd.Backend.Tests.Hosting;

public sealed class TranscriptHistoryRoutesTests {
  [Fact]
  public async Task RemovedTranscriptRoutesAreUnavailable() {
    using var database = new TemporaryDatabase();
    await using var server = new RunningServer(RunningServer.OptionsFor(database));
    await server.WaitForReadyAsync();
    Guid sessionId = await CreateSessionAsync(server.Client);

    await AssertStatusAsync(server.Client, HttpMethod.Get,
        $"/api/sessions/{sessionId}/history?mode=latest&expectedHistoryRevision=0", HttpStatusCode.NotFound);
    await AssertStatusAsync(server.Client, HttpMethod.Get,
        $"/api/sessions/{sessionId}/positions?expectedHistoryRevision=0", HttpStatusCode.NotFound);
  }

  [Fact]
  public async Task TranscriptDetailsValidateInputsAndCheckRevisionBeforeBoundaryLookup() {
    using var database = new TemporaryDatabase();
    await using var server = new RunningServer(RunningServer.OptionsFor(database));
    await server.WaitForReadyAsync();
    Guid sessionId = await CreateSessionAsync(server.Client);
    string session = $"/api/sessions/{sessionId}";
    await AssertStatusAsync(server.Client, HttpMethod.Get,
        $"{session}/compactions/{Guid.NewGuid()}?expectedHistoryRevision=", HttpStatusCode.BadRequest);

    string path = $"{session}/prepass/{Guid.Empty:D}";
    await AssertStatusAsync(server.Client, HttpMethod.Get, $"{path}/unknown?historyRevision=0", HttpStatusCode.BadRequest);
    await AssertStatusAsync(server.Client, HttpMethod.Get, $"{path}/tools?historyRevision=0&candidateOffset=-1", HttpStatusCode.BadRequest);
    await AssertStatusAsync(server.Client, HttpMethod.Get, $"{path}/tools?historyRevision=1", HttpStatusCode.Conflict);
    await AssertStatusAsync(server.Client, HttpMethod.Get, $"{path}/tools?historyRevision=0", HttpStatusCode.NotFound);
  }
}
