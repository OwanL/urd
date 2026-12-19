namespace Urd.Server;

internal sealed class McpCommands(McpConnections mcp) {
  [Command("mcp list", "List saved MCP servers by page. Offset starts at 0; limit is 1–100. Tool counts are cached, not a live availability check. LAN hosting pauses agent access; remote availability can still change.")]
  public object List(int offset = 0, int limit = 50) {
    if (offset < 0 || limit is < 1 or > 100)
      throw new CliException("Use a nonnegative offset and a limit of 1–100.");
    IReadOnlyList<McpConnectionInfo> servers = mcp.List();
    return new {
      total = servers.Count,
      offset,
      limit,
      servers = servers.Skip(offset).Take(limit).Select(server => new {
        server.Id,
        server.Name,
        credentialKind = server.Authentication,
        savedToolCount = server.Tools.Length
      }),
      credentialStorageAvailable = mcp.CredentialStorageAvailable,
      agentToolsPaused = mcp.AgentToolsPaused
    };
  }

  [Command("mcp inspect", "Inspect one saved MCP server by ID, including its full endpoint and a page of cached tool names. Offset starts at 0; limit is 1–100. Tool availability is not checked.")]
  public object Inspect(Guid serverId, int offset = 0, int limit = 50) {
    if (offset < 0 || limit is < 1 or > 100)
      throw new CliException("Use a nonnegative offset and a limit of 1–100.");
    var server = mcp.Inspect(serverId) ?? throw new CliException("MCP server not found.");
    string[] tools = server.Tools.Skip(offset).Take(limit).ToArray();
    return new {
      server.Id,
      server.Name,
      server.Url,
      credentialKind = server.Authentication,
      savedToolCount = server.Tools.Length,
      offset,
      limit,
      savedTools = tools,
      hasMoreTools = offset < server.Tools.Length - tools.Length,
      credentialStorageAvailable = mcp.CredentialStorageAvailable,
      agentToolsPaused = mcp.AgentToolsPaused
    };
  }

  [Command("mcp connect", "Start automatic authentication for a remote MCP server. OAuth may require credential storage. Use `mcp status` to check it and `mcp handoff` to deliberately expose its sign-in URL.")]
  public object Connect(string url) => Start(new(url, "automatic", null, null));

  [Command("mcp connect-secret", "Connect with a bearer secret or --header-name custom header. Supply the secret through protected stdin, never an argument. Credential storage requires platform support (currently Windows).")]
  public object ConnectSecret(string url, SecretInput secret, string? headerName = null) =>
      Start(new(url, headerName is null ? "bearerToken" : "customHeader", headerName, secret.Value));

  [Command("mcp reconnect", "Reconnect a saved MCP server by ID.")]
  public object Reconnect(Guid serverId) {
    Guid operationId = mcp.Reconnect(serverId);
    return Started(operationId);
  }

  [Command("mcp remove", "Remove a saved MCP server by ID.", ChangesProfile = true)]
  public object Remove(Guid serverId) {
    if (!mcp.Remove(serverId))
      throw new CliException("MCP server not found.");
    return new { removed = true, serverId };
  }

  [Command("mcp status", "Check an MCP connection attempt by ID. Sign-in URLs are only returned by `mcp handoff`.")]
  public object Status(Guid operationId) {
    var operation = FindOperation(operationId);
    return new {
      operationId = operation.Id,
      operation.ServerId,
      operation.State,
      operation.Message,
      authorizationRequired = operation.State == "signIn"
    };
  }

  [Command("mcp handoff", "Deliberately return a pending MCP sign-in URL for handoff to the user. Does not open a browser.")]
  public object Handoff(Guid operationId) {
    var operation = FindOperation(operationId);
    if (operation.State != "signIn" || operation.AuthorizationUrl is null)
      throw new CliException("No MCP sign-in handoff is available.");
    return new { operationId = operation.Id, operation.ServerId, authorizationUrl = operation.AuthorizationUrl };
  }

  [Command("mcp cancel", "Cancel a running MCP connection attempt by ID.")]
  public object Cancel(Guid operationId) {
    if (!mcp.Cancel(operationId))
      throw new CliException("MCP attempt is not running or was not found.");
    return new { operationId, cancellationRequested = true };
  }

  private object Start(McpConnectRequest request) {
    Guid operationId = mcp.Start(request);
    return Started(operationId);
  }

  private object Started(Guid operationId) {
    var operation = FindOperation(operationId);
    return new { operationId = operation.Id, operation.ServerId };
  }

  private McpOperationStatus FindOperation(Guid operationId) => mcp.Get(operationId)
      ?? throw new CliException("MCP attempt not found.");
}
