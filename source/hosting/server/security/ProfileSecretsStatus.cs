using System.Text.Json.Serialization;

namespace Urd.Server;

internal enum ProfileSecretsState {
  Initializing,
  Available,
  Unavailable,
  KeyUnavailable,
  InvalidData
}

internal sealed record ProfileSecretsStatus(ProfileSecretsState State, string? Message = null,
    string? SetupCommand = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Pending = false);
