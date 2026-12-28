using System.ClientModel;
using System.ClientModel.Primitives;
using OpenAI;

#pragma warning disable OPENAI001 // The pinned SDK's authentication-policy APIs.

namespace Urd.Core.Providers;

// Selects SDK authentication from the connection's configured method and current credentials.
internal static class ProviderSdkAuthentication {
  internal static AuthenticationPolicy Create(ProviderConnection connection, ProviderCredentials? credentials) {
    if (connection.Authentication == AuthenticationMethod.None)
      return KeylessAuthenticationPolicy.Instance;
    return ApiKeyAuthenticationPolicy.CreateBearerAuthorizationPolicy(new ApiKeyCredential(BearerToken(connection, credentials)));
  }

  internal static string BearerToken(ProviderConnection connection, ProviderCredentials? credentials) {
    if (connection.Route == ProviderRoute.OpenCodeGo && !connection.IsOpenCodeGo)
      throw new ProviderOperationException(ProviderFailure.ConnectionChanged);
    string? token = connection.Authentication switch {
      AuthenticationMethod.ApiKey => credentials?.ApiKey,
      AuthenticationMethod.OAuth when credentials?.RequiresSignIn == false => credentials.AccessToken,
      _ => null
    };
    if (string.IsNullOrWhiteSpace(token))
      throw new ProviderOperationException(ProviderFailure.AuthenticationRequired);
    return token;
  }
}

#pragma warning restore OPENAI001
