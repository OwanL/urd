using System.Net;
using Microsoft.Extensions.AI;
using Urd.Backend.Tests.Support;
using Urd.Core.Providers;
using Xunit;

#pragma warning disable MEAI001

namespace Urd.Backend.Tests.Providers;

public sealed class ProviderErrorDetailsTests {
  [Theory]
  [InlineData(400, "Permanent")]
  [InlineData(401, "Permanent")]
  [InlineData(408, "Transient")]
  [InlineData(429, "Transient")]
  [InlineData(500, "Transient")]
  [InlineData(503, "Transient")]
  [InlineData(529, "Transient")]
  public void HttpClassificationUsesStatus(int status, string kind) {
    var error = ProviderOperationException.FromHttpError(status, null, null, null, null, TimeSpan.FromSeconds(4), null);
    Assert.Equal(kind, error.FailureKind.ToString());
    Assert.Equal(kind == "Transient" ? TimeSpan.FromSeconds(4) : null, error.RetryAfter);
  }

  [Fact]
  public void QuotaAndCleanupAreNeverTransient() {
    Assert.Equal(ProviderFailureKind.Quota,
        ProviderOperationException.FromHttpError(429, "insufficient_quota", null, null, null, null, null).FailureKind);
    Assert.Equal(ProviderFailureKind.Transient, ProviderOperationException.StreamInterrupted().FailureKind);
    Assert.Equal(ProviderFailureKind.Transient, ProviderOperationException.Timeout("timeout").FailureKind);
    Assert.Equal(ProviderFailureKind.Permanent, ProviderOperationException.Timeout("timeout", cleanupFailed: true).FailureKind);
    var invalid = ProviderOperationException.FromProviderError(new HttpRequestException("outer",
        new ResponsesSocketStream.ReceiveException(ResponsesSocketStream.ReceiveFailure.InvalidEvent)), socketTransport: true);
    Assert.Equal(ProviderFailureKind.Permanent, invalid.FailureKind);
    Assert.False(invalid.IsSocketConnectionLost);
    var transport = ProviderOperationException.FromProviderError(new IOException());
    Assert.Equal(ProviderFailureKind.Transient, transport.FailureKind);
    Assert.Equal(ProviderFailureKind.Permanent, ProviderOperationException.FromCleanupFailure(transport).FailureKind);
  }

  [Fact]
  public async Task HttpProviderMessageIsRetainedAfterKnownCredentialsAreRedacted() {
    const string message = "provider echoed api-key-secret access-token-secret refresh-token-secret id-token-secret nonce-secret";
    var error = await RequestFailureAsync($"{{\"error\":{{\"message\":\"{message}\",\"code\":\"invalid_request\",\"param\":\"input\"}}}}",
        HttpStatusCode.BadRequest);

    Assert.Equal(ProviderFailure.ProviderUnavailable, error.Failure);
    Assert.Contains("HTTP 400", error.Message);
    Assert.Contains("provider echoed", error.Message);
    Assert.Contains("code=invalid_request", error.Message);
    Assert.Contains("param=input", error.Message);
    Assert.Contains("[redacted]", error.Message);
    Assert.DoesNotContain("api-key-secret", error.Message);
    Assert.DoesNotContain("access-token-secret", error.Message);
    Assert.DoesNotContain("refresh-token-secret", error.Message);
    Assert.DoesNotContain("id-token-secret", error.Message);
    Assert.DoesNotContain("nonce-secret", error.Message);
    Assert.Null(error.InnerException);
  }

  [Theory]
  [InlineData("response.failed")]
  [InlineData("error")]
  public async Task ResponsesStreamErrorMessageIsRetainedAndRedacted(string terminal) {
    string wire = OpenAIStreams.ResponseStream(terminal: terminal)
        .Replace("synthetic-private", "stream echoed api-key-secret", StringComparison.Ordinal);
    var error = await StreamFailureAsync(wire);

    Assert.Equal(ProviderFailure.ProviderUnavailable, error.Failure);
    Assert.Equal(ProviderFailureKind.Transient, error.FailureKind);
    Assert.Contains("stream echoed", error.Message);
    Assert.Contains("[redacted]", error.Message);
    Assert.DoesNotContain("api-key-secret", error.Message);
    Assert.Null(error.InnerException);
  }

  [Theory]
  [InlineData("server_error", ProviderFailure.ProviderUnavailable, "Transient")]
  [InlineData("invalid_request_error", ProviderFailure.ProviderUnavailable, "Permanent")]
  [InlineData("insufficient_quota", ProviderFailure.ProviderUnavailable, "Quota")]
  [InlineData("context_length_exceeded", ProviderFailure.ContextWindowExceeded, "Permanent")]
  [InlineData("rate_limit_exceeded", ProviderFailure.RateLimited, "Transient")]
  public async Task RepeatedErrorPreservesTheFirstFailureAndItsClassification(string code, ProviderFailure expected, string kind) {
    string wire = OpenAIStreams.ResponseStream(terminal: null) +
        OpenAIStreams.Event("error", new { type = "error", sequence_number = 2, code, message = "first api-key-secret" }) +
        OpenAIStreams.Event("error", new { type = "error", sequence_number = 3, code, message = "second" });
    var failure = await StreamFailureAsync(wire);

    Assert.Equal(expected, failure.Failure);
    Assert.Equal($"{expected}: first [redacted]; code={code}", failure.Message);
    Assert.Equal(kind, failure.FailureKind.ToString());
    Assert.False(failure.IsRetryableRateLimit);
  }

  [Theory]
  [InlineData("{}", true)]
  [InlineData("{\"error\":{\"code\":\"rate_limit_exceeded\"}}", true)]
  [InlineData("{\"error\":{\"code\":\"insufficient_quota\"}}", false)]
  [InlineData("{\"error\":{\"type\":\"insufficient_quota\"}}", false)]
  [InlineData("{\"error\":{\"code\":\"billing_hard_limit_reached\"}}", false)]
  [InlineData("{\"error\":{\"type\":\"usage_limit_reached\"}}", false)]
  public async Task Http429ExcludesKnownQuotaErrors(string body, bool retryable) {
    var error = await RequestFailureAsync(body, HttpStatusCode.TooManyRequests, "12");
    Assert.Equal(retryable ? ProviderFailure.RateLimited : ProviderFailure.ProviderUnavailable, error.Failure);
    Assert.Equal(retryable, error.IsRetryableRateLimit);
    Assert.Equal(retryable ? TimeSpan.FromSeconds(12) : null, error.RetryAfter);
  }

  [Theory]
  [InlineData("0", 0)]
  [InlineData("17", 17)]
  [InlineData("-1", null)]
  [InlineData("not-a-date", null)]
  public async Task RetryAfterSecondsAreValidated(string header, int? seconds) {
    var error = await RequestFailureAsync("{}", HttpStatusCode.TooManyRequests, header);
    Assert.True(error.IsRetryableRateLimit);
    Assert.Equal(seconds is null ? null : TimeSpan.FromSeconds(seconds.Value), error.RetryAfter);
  }

  [Fact]
  public async Task OversizedRetryAfterIsNotDiscardedAsAnInvalidDelay() {
    var error = await RequestFailureAsync("{}", HttpStatusCode.TooManyRequests, "99999999999999999999");
    Assert.Equal(TimeSpan.MaxValue, error.RetryAfter);
  }

  [Theory]
  [InlineData("r")]
  [InlineData("dddd, dd-MMM-yy HH:mm:ss 'GMT'")]
  [InlineData("ddd MMM d HH:mm:ss yyyy")]
  public async Task RetryAfterHttpDateIsSupported(string format) {
    string header = DateTimeOffset.UtcNow.AddMinutes(2).ToString(format, System.Globalization.CultureInfo.InvariantCulture);
    var error = await RequestFailureAsync("{}", HttpStatusCode.TooManyRequests, header);
    Assert.InRange(error.RetryAfter!.Value, TimeSpan.FromSeconds(110), TimeSpan.FromMinutes(2));
  }

  [Theory]
  [InlineData("17", 17)]
  [InlineData("Tue, 01 Jan 2030 00:02:00 GMT", 120)]
  [InlineData("Mon, 31 Dec 2029 23:59:00 GMT", 0)]
  public async Task RetryAfterUsesInjectedClockForBothProviders(string header, int seconds) {
    var clock = new FixedClock();
    var openAI = await RequestFailureAsync("{}", HttpStatusCode.TooManyRequests, header, clock);
    using var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("{}") };
    response.Headers.TryAddWithoutValidation("Retry-After", header);
    var anthropic = await AnthropicErrors.FromHttpAsync(response, null, default, clock);

    Assert.Equal(TimeSpan.FromSeconds(seconds), openAI.RetryAfter);
    Assert.Equal(TimeSpan.FromSeconds(seconds), anthropic.RetryAfter);
  }

  private sealed class FixedClock : TimeProvider {
    public override DateTimeOffset GetUtcNow() => new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
  }

  [Theory]
  [InlineData("response.failed")]
  [InlineData("error")]
  public async Task StreamRateLimitIsTypedButNotSafeToReplay(string terminal) {
    string wire = OpenAIStreams.ResponseStream(terminal: terminal).Replace("server_error", "rate_limit_exceeded", StringComparison.Ordinal);
    var error = await StreamFailureAsync(wire);
    Assert.Equal(ProviderFailure.RateLimited, error.Failure);
    Assert.False(error.IsRetryableRateLimit);
    Assert.Null(error.RetryAfter);
  }

  private static async Task<ProviderOperationException> StreamFailureAsync(string wire) {
    using var handler = new ScriptedOpenAIHandler(wire);
    using var http = new HttpClient(handler);
    return await Assert.ThrowsAsync<ProviderOperationException>(async () => {
      await foreach (var update in new OpenAIInferenceClient(http).GetStreamingResponseAsync(
          State(), [new ChatMessage(ChatRole.User, "hello")], new ChatOptions { ModelId = "fixture-model" }, default)) {
        Assert.Null(update.FinishReason);
      }
    });
  }

  private static async Task<ProviderOperationException> RequestFailureAsync(string body, HttpStatusCode status,
      string? retryAfter = null, TimeProvider? clock = null) {
    using var handler = new ErrorHandler(body, status, retryAfter);
    using var http = new HttpClient(handler);
    return await Assert.ThrowsAsync<ProviderOperationException>(async () => {
      await foreach (var _ in new OpenAIInferenceClient(http).GetStreamingResponseAsync(
          State(), [new ChatMessage(ChatRole.User, "hello")], new ChatOptions { ModelId = "fixture-model" }, default, clock: clock)) {
        Assert.Fail("HTTP rejection must not yield updates.");
      }
    });
  }

  private sealed class ErrorHandler(string body, HttpStatusCode status, string? retryAfter) : HttpMessageHandler {
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
      var response = new HttpResponseMessage(status) { RequestMessage = request, Content = new StringContent(body) };
      response.Content.Headers.ContentType = new("application/json");
      if (retryAfter is not null) response.Headers.TryAddWithoutValidation("Retry-After", retryAfter);
      return Task.FromResult(response);
    }
  }

  private static ProviderState State() => new(
      new(Guid.NewGuid(), "Fixture", ProviderRoute.Custom, LlmApi.OpenAIResponses,
          new Uri("https://fixture.invalid/v1"), AuthenticationMethod.None),
      1, 1, null,
      new ProviderCredentials("api-key-secret", "access-token-secret", "refresh-token-secret", "id-token-secret",
          null, [], Nonce: "nonce-secret"),
      false, null);
}

#pragma warning restore MEAI001
