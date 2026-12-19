namespace Urd.Server;

// Never put the credential in an argument, a JSON settings object or a command result.
internal sealed class SecretInput(string value) {
  internal string Value { get; } = value.TrimEnd('\r', '\n');
}
