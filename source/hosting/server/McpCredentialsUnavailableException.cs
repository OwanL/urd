namespace Urd.Server;

internal sealed class McpCredentialsUnavailableException() : InvalidOperationException(Description) {
  internal const string Description = "Authenticated MCP connections are only supported on Windows.";
}
