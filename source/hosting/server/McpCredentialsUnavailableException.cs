namespace Urd.Server;

internal sealed class McpCredentialsUnavailableException() : InvalidOperationException(Description) {
  internal const string Description = "MCP credential protection is unavailable.";
}
