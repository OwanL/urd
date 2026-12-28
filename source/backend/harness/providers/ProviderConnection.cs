using Urd.Core.Security;

namespace Urd.Core.Providers;

// A secret-free view of one saved provider connection.
public sealed record ProviderConnection(
    Guid Id, string Name, ProviderRoute Route, LlmApi Api, Uri Endpoint,
    AuthenticationMethod Authentication) {
  internal static readonly Uri OpenAIEndpoint = new("https://api.openai.com/v1/");

  // Compatible URLs alone are not authorization to open a socket or send a plan credential.
  internal bool SupportsResponsesSocket => Api == LlmApi.OpenAIResponses && Endpoint.AbsoluteUri == OpenAIEndpoint.AbsoluteUri &&
      (Route, Authentication) is (ProviderRoute.ChatGpt, AuthenticationMethod.OAuth) or (ProviderRoute.OpenAI, AuthenticationMethod.ApiKey);
  internal bool IsOpenCodeGo => Api == LlmApi.OpenAIChatCompletions && Endpoint.AbsoluteUri == OpenCodeGoRequest.InferenceEndpoint.AbsoluteUri &&
      (Route, Authentication) is (ProviderRoute.Custom, AuthenticationMethod.ApiKey) or (ProviderRoute.OpenCodeGo, AuthenticationMethod.OAuth);
  internal bool IsOpenRouter => Route == ProviderRoute.Custom && Api == LlmApi.OpenAIChatCompletions &&
      Authentication == AuthenticationMethod.ApiKey && Endpoint.AbsoluteUri == "https://openrouter.ai/api/v1/";
  internal bool IsGemini => Route == ProviderRoute.Custom && Api == LlmApi.OpenAIChatCompletions &&
      Authentication == AuthenticationMethod.ApiKey && Endpoint.AbsoluteUri == "https://generativelanguage.googleapis.com/v1beta/openai/";
}

public enum ProviderRoute { OpenAI, ChatGpt, Custom, GitHubCopilot, OpenCodeGo }
public enum LlmApi { OpenAIResponses, OpenAIChatCompletions, AnthropicMessages }
public enum AuthenticationMethod { None, ApiKey, OAuth }

// The editable settings of a custom API connection, without credentials.
public sealed record CustomProviderSettings(
    string Name, LlmApi Api, Uri Endpoint, AuthenticationMethod Authentication);

// A private committed view used to fence asynchronous results against later changes.
internal sealed record ProviderState(
    ProviderConnection Connection, long Generation, long CredentialVersion,
    ProviderRegistration? Registration, ProviderCredentials? Credentials,
    bool Disconnecting, ProviderModelCatalog? Catalog,
    bool HasSavedCredentials = false, ProfileSecretFailure? CredentialsFailure = null) {
  internal void RequireCredentialsAvailable() {
    if (CredentialsFailure is not null)
      throw new ProviderOperationException(ProviderFailure.CredentialsUnavailable);
  }

  public override string ToString() => $"Provider connection {Connection.Id}";
}
