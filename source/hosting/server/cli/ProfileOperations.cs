using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Urd.Core.Preferences;
using Urd.Core.Providers;
using Urd.Core.Sessions;

namespace Urd.Server;

// Command metadata is shared across profiles. Managers and the selected store are not.
internal sealed class ProfileOperations(string root, Action changed, params object[] groups) {
  internal static CommandCatalog Commands { get; } = new(typeof(DiagnosticCommands), typeof(ProviderCommands),
      typeof(SettingsCommands), typeof(McpCommands), typeof(SessionCommands), typeof(SessionTranscriptCommands));
  internal static JsonSerializerOptions Json { get; } = new(JsonSerializerDefaults.Web) {
    Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) },
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    AllowDuplicateProperties = false,
    NumberHandling = JsonNumberHandling.Strict
  };

  internal SqlReader Sql { get; } = new(root);

  internal async Task<byte[]> RunAsync(ProfileRequest request, CancellationToken stopping) {
    try {
      var parsed = Commands.Parse(request.Arguments);
      var handler = Commands.Resolve(parsed);
      object? result = await handler.InvokeAsync(groups, parsed, request.Input, stopping);
      if (handler.Command.ChangesProfile)
        changed();
      byte[] reply = JsonSerializer.SerializeToUtf8Bytes(new { result }, Json);
      return reply.Length <= ProfileDiscovery.MaximumResponse ? reply : Failure("Result exceeds 64 KiB. Request less data.");
    } catch (Exception failure) {
      // Don't echo rejected arguments, paths, remote error bodies or credentials.
      Exception cause = failure is TargetInvocationException { InnerException: { } inner } ? inner : failure;
      return cause switch {
        CliException cli => Failure(cli.Message, cli.ExitCode),
        HistoryRevisionConflictException => Failure("Session history changed. Read the session again."),
        AuxiliaryModelUnavailableException => Failure("No available model in that bucket. Check urd settings buckets and urd providers list."),
        PreferenceChangedException => Failure("Preference changed. Read the current settings and review your edit before retrying."),
        ProviderOperationException { Failure: ProviderFailure.ConnectionChanged } =>
            Failure("Provider changed. Inspect the current connection before retrying."),
        ArgumentException or FormatException => Failure("Invalid argument or value. Check the command's --help.", 2),
        JsonException => Failure("Invalid JSON input. Check the command's --help.", 2),
        KeyNotFoundException => Failure("No matching resource. Check its ID."),
        McpCredentialsUnavailableException => Failure(McpCredentialsUnavailableException.Description),
        ProviderOperationException provider => Failure($"Provider operation failed: {provider.Failure}."),
        OperationCanceledException => Failure("Command cancelled or timed out. Check the profile before retrying."),
        _ => Failure("Profile command failed. Check urd status --verbose and urd logs.")
      };
    }
  }

  internal static byte[] Failure(string error, int exit = 1) => JsonSerializer.SerializeToUtf8Bytes(new { exit, error });
}

internal sealed record ProfileRequest(string[] Arguments, string? Input) {
  public override string ToString() => "Profile command";
}
